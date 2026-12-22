using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService;

/// <summary>What <see cref="SnapServiceAccount"/> does to the machine, behind a seam so tests need neither Linux nor root.</summary>
internal interface ISnapHost
{
    bool IsLinux { get; }

    uint EffectiveUserId { get; }

    string? Variable(string name);

    bool TryFindAccount(string name, out uint uid, out uint gid);

    /// <summary>Runs a program and throws when it does not exit with 0.</summary>
    void Run(string program, params string[] arguments);

    bool DirectoryExists(string path);

    /// <summary>A real directory (not a link) owned by root.</summary>
    bool IsRootOwnedDirectory(string path);

    string? ReadText(string path);

    void WriteText(string path, string content);

    /// <summary>Replaces this process. Returns only by throwing.</summary>
    void Exec(string program, IReadOnlyList<string> arguments);
}

/// <summary>
/// The snap daemon is started as root (snapd cannot run a classic daemon as an account of our own). Before anything else, this creates the
/// <c>vardyparty</c> system account, hands it the service's state, and re-executes the service as that account, so the service (and the
/// Chromium it runs) never serves a request as root and the VPN profile is sealed to the account it runs as (local-service #62). Every start
/// does this, so an upgrade from a root-running snap needs no manual step. Any failure ends the process: it never carries on as root.
/// </summary>
internal static class SnapServiceAccount
{
    public const string SnapName = "vardyparty-local-service";
    public const string StateDirectory = "/var/lib/vardyparty-local-service";
    public const string KeyDirectory = UnixServiceVpnKeySeal.DirectoryPath;
    private const string ShareFolder = "VardyParty.LocalService";

    /// <summary>Where a root-running snap left its state when it had no <c>~/.local/share</c> (see <see cref="HostShareStore.DefaultFilePath"/>).</summary>
    public const string TemporaryStateDirectory = "/tmp/" + ShareFolder;

    public static void DropPrivileges(ISnapHost host, string? executable, IReadOnlyList<string> arguments)
    {
        if (!host.IsLinux || host.EffectiveUserId != 0 || host.Variable("SNAP_NAME") != SnapName)
        {
            return;
        }

        var common = host.Variable("SNAP_COMMON");
        if (string.IsNullOrWhiteSpace(common) || string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException("The snap daemon cannot tell where it is installed; it will not run as root.");
        }

        var account = VpnProfileAccess.ServiceAccountName;
        if (!host.TryFindAccount(account, out var uid, out var gid))
        {
            host.Run("/usr/sbin/useradd", "--system", "--user-group", "--no-create-home", "--home-dir", StateDirectory, "--shell", "/usr/sbin/nologin", account);
            if (!host.TryFindAccount(account, out uid, out gid))
            {
                throw new InvalidOperationException($"The {account} account could not be created; the service will not run as root.");
            }
        }

        if (uid == 0)
        {
            throw new InvalidOperationException($"The {account} account is root; the service will not run as root.");
        }

        var owner = string.Create(CultureInfo.InvariantCulture, $"{uid}:{gid}");

        // Both live directly under root-owned /var/lib, so the service cannot swap them for links.
        foreach (var directory in new[] { StateDirectory, KeyDirectory })
        {
            host.Run("/bin/mkdir", "-p", directory);
            host.Run("/bin/chown", "-R", "-h", owner, directory);
            host.Run("/bin/chmod", "700", directory);
        }

        var home = common + "/home";
        var data = home + "/.local/share";
        var browsers = common + "/browsers";
        var marker = common + "/.service-account";
        if (host.ReadText(marker) != owner || !host.DirectoryExists(data) || !host.DirectoryExists(browsers))
        {
            MoveState(host, common, data);
            host.Run("/bin/mkdir", "-p", data, browsers);
            // -h and -R never follow links, so nothing outside these trees changes owner.
            host.Run("/bin/chown", "-R", "-h", owner, home, browsers);
            host.WriteText(marker, owner);
        }

        var command = new List<string>
        {
            "--reuid=" + uid.ToString(CultureInfo.InvariantCulture),
            "--regid=" + gid.ToString(CultureInfo.InvariantCulture),
            "--init-groups",
            "--",
            "/usr/bin/env",
            // The daemon starts in root's own snap directory, which the account cannot enter.
            "--chdir=" + home,
            "HOME=" + home,
            "XDG_DATA_HOME=" + data,
            executable
        };
        command.AddRange(arguments);
        Console.WriteLine($"Running as the {account} account (uid {uid}).");
        host.Exec("/usr/bin/setpriv", command);
    }

    /// <summary>
    /// Copies the root-running snap's state (host share, Data Protection keys, TLS certificate that Clients pin) to the new home, once.
    /// Copied aside and renamed, so a start that is interrupted never leaves half of it in place.
    /// </summary>
    private static void MoveState(ISnapHost host, string common, string data)
    {
        var target = data + "/" + ShareFolder;
        if (host.DirectoryExists(target))
        {
            return;
        }

        var previousData = host.Variable("XDG_DATA_HOME") is { Length: > 0 } xdg ? xdg : host.Variable("HOME") + "/.local/share";
        var source = new[] { previousData + "/" + ShareFolder, TemporaryStateDirectory }.FirstOrDefault(host.IsRootOwnedDirectory);
        if (source is null)
        {
            return;
        }

        var staging = common + "/.migrating";
        host.Run("/bin/rm", "-rf", staging);
        host.Run("/bin/cp", "-a", source, staging);
        host.Run("/bin/mkdir", "-p", data);
        host.Run("/bin/mv", staging, target);
    }
}

internal sealed class LinuxSnapHost : ISnapHost
{
    public bool IsLinux => OperatingSystem.IsLinux();

    public uint EffectiveUserId => OperatingSystem.IsWindows() ? uint.MaxValue : VpnProfileAccess.CurrentEuid();

    public string? Variable(string name) => Environment.GetEnvironmentVariable(name);

    public bool TryFindAccount(string name, out uint uid, out uint gid) => VpnProfileAccess.TryLookupAccount(name, out uid, out gid);

    public void Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException(program + " did not start.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{program} exited with {process.ExitCode}; the service will not run as root.");
        }
    }

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public bool IsRootOwnedDirectory(string path) =>
        Directory.Exists(path)
        && new DirectoryInfo(path).LinkTarget is null
        && VpnProfileAccess.TryReadOwnerUid(path, out var owner)
        && owner == 0;

    public string? ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    public void WriteText(string path, string content) => File.WriteAllText(path, content);

    public void Exec(string program, IReadOnlyList<string> arguments)
    {
        // execv: same process id, so snapd / systemd keep supervising this very process.
        ExecV(program, [program, .. arguments, null]);
        throw new InvalidOperationException($"{program} could not be executed (errno {Marshal.GetLastPInvokeError()}); the service will not run as root.");
    }

    [DllImport("libc", EntryPoint = "execv", SetLastError = true)]
    private static extern int ExecV(string path, string?[] argv);
}
