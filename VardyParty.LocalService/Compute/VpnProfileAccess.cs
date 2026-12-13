using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Seals VPN profile files to the local-service account.
/// Windows: Network Service or LocalSystem. Linux and macOS: <see cref="ServiceAccountName"/>,
/// resolved with getpwnam so a dscl account and a useradd account are both visible.
/// The account that uploaded the profile is not granted access. Root is not the service account.
/// </summary>
public static class VpnProfileAccess
{
    public const string ServiceAccountName = "vardyparty";

    public static bool IsServiceProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsIsServiceProcess();
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return TryResolveServiceAccount(out var uid, out _) && CurrentEuid() == uid;
        }

        return false;
    }

    /// <summary>The refusal text for a local-service that is not running as its service account.</summary>
    public const string NotServiceAccountMessage = VpnProfileNotPermittedException.DefaultMessage;

    public static void RequireServiceProcess()
    {
        if (!IsServiceProcess())
        {
            throw new VpnProfileNotPermittedException();
        }
    }

    public static void LockToService(string path)
    {
        RequireServiceProcess();
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User
                ?? throw new VpnProfileNotPermittedException();
            GrantWindows(path, sid);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (!TryResolveServiceAccount(out var uid, out var gid))
            {
                throw new VpnProfileNotPermittedException();
            }

            var alreadyOwned = TryReadOwnerUid(path, out var owner) && owner == uid;
            if (Lchown(path, uid, gid) != 0 && !alreadyOwned)
            {
                throw new InvalidOperationException("VPN profile could not be sealed for the local-service account.");
            }

            var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            if (Directory.Exists(path))
            {
                mode |= UnixFileMode.UserExecute;
            }

            File.SetUnixFileMode(path, mode);
        }

        if (!IsServiceAccountOnly(path))
        {
            throw new InvalidOperationException("VPN profile could not be sealed for the local-service account.");
        }
    }

    public static bool IsServiceAccountOnly(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || (!File.Exists(path) && !Directory.Exists(path)))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return WindowsIsServiceAccountOnly(path);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            if (!TryResolveServiceAccount(out var serviceUid, out _))
            {
                return false;
            }

            if (!TryReadOwnerUid(path, out var ownerUid))
            {
                return false;
            }

            return UnixModeAndOwnerSealed(ownerUid, serviceUid, File.GetUnixFileMode(path), Directory.Exists(path));
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="ownerUid"/> is the dedicated service uid and the mode is
    /// 0600 for a file or 0700 for a directory. Uid 0 is rejected.
    /// </summary>
    internal static bool UnixModeAndOwnerSealed(uint ownerUid, uint serviceUid, UnixFileMode mode, bool isDirectory)
    {
        if (serviceUid == 0 || ownerUid != serviceUid)
        {
            return false;
        }

        var forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        if ((mode & forbidden) != 0 || (mode & UnixFileMode.UserRead) == 0)
        {
            return false;
        }

        return !isDirectory || (mode & UnixFileMode.UserExecute) != 0;
    }

    /// <summary>
    /// Accepts a getpwnam result for the service account. A missing account and uid 0 are rejected.
    /// </summary>
    internal static bool TryAcceptLookedUpAccount(bool found, uint uid, uint gid, out uint acceptedUid, out uint acceptedGid)
    {
        if (!found || uid == 0)
        {
            acceptedUid = 0;
            acceptedGid = 0;
            return false;
        }

        acceptedUid = uid;
        acceptedGid = gid;
        return true;
    }

    /// <summary>
    /// getpwnam_r lookup. On macOS this sees Directory Services accounts created with dscl.
    /// On Linux it sees useradd entries. Returns false on Windows without calling libc.
    /// </summary>
    internal static bool TryLookupAccount(string name, out uint uid, out uint gid)
    {
        uid = 0;
        gid = 0;
        if (string.IsNullOrWhiteSpace(name) || (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()))
        {
            return false;
        }

        var bufferLength = 4096;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var pwd = Marshal.AllocHGlobal(PasswdStructBytes);
            var buffer = Marshal.AllocHGlobal(bufferLength);
            try
            {
                var zeros = new byte[PasswdStructBytes];
                Marshal.Copy(zeros, 0, pwd, zeros.Length);
                var rc = GetPwnamR(name, pwd, buffer, (nuint)bufferLength, out var result);
                if (rc == Erange)
                {
                    bufferLength *= 2;
                    continue;
                }

                if (rc != 0 || result == IntPtr.Zero)
                {
                    return false;
                }

                // 64-bit Linux and macOS passwd: two pointers, then uid and gid.
                uid = unchecked((uint)Marshal.ReadInt32(result, 16));
                gid = unchecked((uint)Marshal.ReadInt32(result, 20));
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(pwd);
                Marshal.FreeHGlobal(buffer);
            }
        }

        return false;
    }

    [UnsupportedOSPlatform("windows")]
    internal static uint CurrentEuid() => GetEuid();

    internal static bool TryReadOwnerUid(string path, out uint uid)
    {
        uid = 0;
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            return false;
        }

        var buffer = new byte[256];
        if (Lstat(path, buffer) != 0)
        {
            return false;
        }

        var offset = OwnerUidOffset();
        if (offset < 0 || offset + sizeof(uint) > buffer.Length)
        {
            return false;
        }

        uid = BitConverter.ToUInt32(buffer, offset);
        return true;
    }

    [SupportedOSPlatform("windows")]
    public static void GrantWindows(string path, SecurityIdentifier sid)
    {
        if (!IsServiceSid(sid))
        {
            throw new VpnProfileNotPermittedException();
        }

        if (Directory.Exists(path))
        {
            var directory = new DirectorySecurity();
            directory.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            directory.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(directory);
            return;
        }

        var file = new FileSecurity();
        file.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        file.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(file);
    }

    [SupportedOSPlatform("windows")]
    public static void GrantCurrentProcess(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User;
        if (sid is null)
        {
            return;
        }

        if (Directory.Exists(path))
        {
            var directory = new DirectorySecurity();
            directory.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            directory.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(directory);
            return;
        }

        var file = new FileSecurity();
        file.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        file.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(file);
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsIsServiceProcess()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User is not null && IsServiceSid(identity.User);
    }

    [SupportedOSPlatform("windows")]
    private static bool WindowsIsServiceAccountOnly(string path)
    {
        var rules = Directory.Exists(path)
            ? new DirectoryInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier))
            : new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));

        var allow = false;
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.IdentityReference is not SecurityIdentifier sid || !IsServiceSid(sid))
            {
                return false;
            }

            if (rule.AccessControlType == AccessControlType.Allow)
            {
                allow = true;
            }
        }

        return allow;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsServiceSid(SecurityIdentifier sid)
    {
        var network = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        return sid.Equals(network) || sid.Equals(system);
    }

    private static bool TryResolveServiceAccount(out uint uid, out uint gid)
    {
        var found = TryLookupAccount(ServiceAccountName, out var lookedUpUid, out var lookedUpGid);
        return TryAcceptLookedUpAccount(found, lookedUpUid, lookedUpGid, out uid, out gid);
    }

    private static int OwnerUidOffset()
    {
        if (OperatingSystem.IsMacOS())
        {
            return 16;
        }

        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 24 : 28;
        }

        return -1;
    }

    private const int PasswdStructBytes = 256;
    private const int Erange = 34;

    [UnsupportedOSPlatform("windows")]
    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    [UnsupportedOSPlatform("windows")]
    [DllImport("libc", EntryPoint = "getpwnam_r", SetLastError = true)]
    private static extern int GetPwnamR(string name, IntPtr pwd, IntPtr buffer, nuint bufferLength, out IntPtr result);

    [UnsupportedOSPlatform("windows")]
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int Lstat(string path, byte[] buffer);

    [UnsupportedOSPlatform("windows")]
    [DllImport("libc", EntryPoint = "lchown", SetLastError = true)]
    private static extern int Lchown(string path, uint owner, uint group);
}
