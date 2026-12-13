using System.Security.Cryptography;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// What the developer-only <c>Vpn:DevUserProfile</c> switch resolved to for this process.
/// </summary>
/// <param name="Active">Dev mode is on: a user-owned profile at <see cref="ProfilePath"/>, not the sealed service store.</param>
/// <param name="IgnoredBecauseService">The key was set but this is the real service account, so it was ignored.</param>
/// <param name="ProfilePath">The profile file to use when <see cref="Active"/>.</param>
/// <param name="RefusedProductionPath">An explicit profile path pointed at the sealed service store; it was dropped for the dev default.</param>
public sealed record VpnDevProfileDecision(
    bool Active,
    bool IgnoredBecauseService,
    string? ProfilePath,
    string? RefusedProductionPath = null)
{
    public static VpnDevProfileDecision Off { get; } = new(false, false, null);
}

/// <summary>
/// Opt-in developer mode so a LocalService run from source, as the developer's own user, can
/// store a VPN profile and test VPN-gated resolving. It never touches the sealed service store:
/// the profile and its key live in a separate user-owned directory, and the real service account
/// ignores the switch. Off by default; no shipped configuration enables it.
/// </summary>
public static class VpnDevProfile
{
    public const string ConfigKey = "Vpn:DevUserProfile";

    public const string EnvironmentVariable = "Vpn__DevUserProfile";

    public const string ActiveWarningTemplate =
        "VPN dev profile mode: profile is encrypted with a key that only your own user account protects, stored in {VpnDevProfilePath}; any process you run as this user can read it, never use on a shared machine";

    public const string IgnoredForServiceWarningTemplate =
        "{VpnDevProfileKey} is set but this is the local-service account: ignored, the sealed VPN profile store stays in use";

    public const string RefusedProductionPathWarningTemplate =
        "VPN dev profile mode: Vpn:ProfilePath {VpnRefusedPath} points into the sealed service store and was ignored; using {VpnDevProfilePath}";

    public static string DefaultDevFilePath()
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidOperationException("No user data directory is available for the VPN dev profile.");
            }

            return Path.Combine(root, "VardyParty.LocalService.Dev", "vpn-profile.dat");
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            var home = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (string.IsNullOrWhiteSpace(home))
            {
                var userHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (string.IsNullOrWhiteSpace(userHome))
                {
                    throw new InvalidOperationException("No user data directory is available for the VPN dev profile.");
                }

                home = Path.Combine(userHome, ".local", "share");
            }

            return Path.Combine(home, "vardyparty-local-service-dev", "vpn-profile.dat");
        }

        throw new PlatformNotSupportedException("VPN profile storage is not available on this platform.");
    }

    /// <param name="requested">The value of <see cref="ConfigKey"/>.</param>
    /// <param name="isServiceProcess">Seam over <see cref="VpnProfileAccess.IsServiceProcess"/>.</param>
    /// <param name="configuredPath">An explicit <c>Vpn:ProfilePath</c>. It wins in dev mode unless it points into the sealed service store.</param>
    public static VpnDevProfileDecision Resolve(bool requested, Func<bool> isServiceProcess, string? configuredPath)
    {
        if (!requested)
        {
            return VpnDevProfileDecision.Off;
        }

        if (isServiceProcess())
        {
            return new VpnDevProfileDecision(false, true, null);
        }

        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return new VpnDevProfileDecision(true, false, DefaultDevFilePath());
        }

        if (PointsIntoServiceStore(configuredPath))
        {
            return new VpnDevProfileDecision(true, false, DefaultDevFilePath(), configuredPath);
        }

        return new VpnDevProfileDecision(true, false, configuredPath);
    }

    /// <summary>
    /// True when <paramref name="path"/> is the production profile file, or anything under the
    /// production profile directory or the Unix key directory, or cannot be shown to be elsewhere.
    /// Both sides are canonicalised first (<see cref="ServicePathCanonicalizer"/>): <c>..</c>, a
    /// <c>\\?\</c> prefix, 8.3 short names, junctions and symbolic links (macOS <c>/var</c>) all resolve
    /// to the same spelling; a UNC root is refused; case is ignored on Windows and macOS.
    /// </summary>
    public static bool PointsIntoServiceStore(string path) =>
        PointsIntoServiceStore(
            path,
            VpnProfileStore.DefaultFilePath(),
            OperatingSystem.IsWindows() ? [] : [UnixServiceVpnKeySeal.DirectoryPath]);

    /// <summary>The same guard against an explicit production file and extra protected directories (tests use temporary ones).</summary>
    public static bool PointsIntoServiceStore(string path, string productionFile, IReadOnlyList<string> extraProtectedDirectories)
    {
        var comparison = ServicePathCanonicalizer.Comparison;
        if (!ServicePathCanonicalizer.TryCanonicalize(path, out var full) ||
            !ServicePathCanonicalizer.TryCanonicalize(productionFile, out var production))
        {
            return true;
        }

        if (string.Equals(full, production, comparison))
        {
            return true;
        }

        var protectedDirectories = new List<string> { Path.GetDirectoryName(production)! };
        foreach (var directory in extraProtectedDirectories)
        {
            if (!ServicePathCanonicalizer.TryCanonicalize(directory, out var canonicalDirectory))
            {
                return true;
            }

            protectedDirectories.Add(canonicalDirectory);
        }

        foreach (var directory in protectedDirectories)
        {
            var root = Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
            if (full.StartsWith(root, comparison) || string.Equals(full + Path.DirectorySeparatorChar, root, comparison))
            {
                return true;
            }
        }

        return false;
    }
    /// <summary>The key seal for an active dev decision, kept beside the dev profile.</summary>
    public static IVpnKeySeal CreateSeal(VpnDevProfileDecision decision)
    {
        if (!decision.Active || string.IsNullOrWhiteSpace(decision.ProfilePath))
        {
            throw new InvalidOperationException("VPN dev profile mode is not active.");
        }

        return new DevUserVpnKeySeal(DevUserVpnKeySeal.KeyPathFor(decision.ProfilePath));
    }

    /// <summary>The user-owned store for an active dev decision. Never sealed to the service account.</summary>
    public static VpnProfileStore CreateStore(VpnDevProfileDecision decision, IVpnKeySeal seal)
    {
        if (!decision.Active || string.IsNullOrWhiteSpace(decision.ProfilePath))
        {
            throw new InvalidOperationException("VPN dev profile mode is not active.");
        }

        return new VpnProfileStore(decision.ProfilePath, new VpnProfileProtector(seal), sealToService: false);
    }
}
/// <summary>
/// Key for the dev profile, kept next to it and usable by the developer's own account. Windows wraps
/// the key with DPAPI (current user); Linux and macOS use a 0600 file. Never used for the service store.
/// </summary>
public sealed class DevUserVpnKeySeal(string keyPath) : IVpnKeySeal
{
    private static readonly byte[] Entropy = "VardyParty.LocalService.VpnProfile.Dev.v1"u8.ToArray();

    public string KeyPath { get; } = keyPath;

    public static string KeyPathFor(string profilePath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(profilePath)) ?? ".", "vpn-key.dev.bin");

    public byte[] GetKey()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(KeyPath));
        if (!string.IsNullOrWhiteSpace(directory))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        if (File.Exists(KeyPath))
        {
            return Read();
        }

        var created = RandomNumberGenerator.GetBytes(32);
        if (!OperatingSystem.IsWindows())
        {
            return CreateOrAdoptUnix(created);
        }

        // Windows: write a private temp file, then move it into place without overwrite (MoveFileEx without
        // replace is atomic): of two racing first calls exactly one wins and the loser reads the winner's key.
        var temp = KeyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteNew(temp, WindowsWrap(created));
            File.Move(temp, KeyPath, overwrite: false);
            return created;
        }
        catch (IOException) when (File.Exists(KeyPath))
        {
            return Read();
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    // Unix: File.Move(overwrite: false) is an existence check followed by rename(2), which replaces the target,
    // so two racing first calls could each return their own key while the file kept only the last one. Create the
    // key file itself with CreateNew (O_EXCL: exactly one caller can create it); the loser adopts the winner's
    // key. A reader that opens the file before the winner has finished writing sees a sharing violation or a short
    // file, and Read() retries until the full 32 bytes are there. No temp file is involved. The create takes no
    // exclusive lock (FileShare.ReadWrite): .NET emulates FileShare.None with flock(2), and a reader holding the
    // shared lock at that instant makes the create fail after the file already exists, leaving it empty for good.
    private byte[] CreateOrAdoptUnix(byte[] created)
    {
        try
        {
            WriteNew(KeyPath, created, FileShare.ReadWrite);
            return created;
        }
        catch (IOException) when (File.Exists(KeyPath))
        {
            return Read();
        }
    }

    private byte[] Read()
    {
        for (var attempt = 0; ; attempt++)
        {
            var stored = ReadWithRetry();
            if (OperatingSystem.IsWindows())
            {
                var unwrapped = WindowsUnwrap(stored);
                return unwrapped.Length == 32 ? unwrapped : throw new CryptographicException("VPN dev profile key is not valid.");
            }

            // Not fully written yet (a racing first call is still writing it): wait for the whole key.
            if (stored.Length == 32)
            {
                return stored;
            }

            // About 10 s: a starved creator thread can take a while to run, a crashed one never finishes.
            if (attempt >= 500)
            {
                throw new CryptographicException("VPN dev profile key is not valid.");
            }

            Thread.Sleep(20);
        }
    }

    // A racing first call may still be moving its temp file into place (a brief sharing violation on Windows).
    private byte[] ReadWithRetry()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return File.ReadAllBytes(KeyPath);
            }
            catch (IOException) when (attempt < 50)
            {
                Thread.Sleep(20);
            }
        }
    }

    private static void WriteNew(string path, byte[] bytes, FileShare share = FileShare.None)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = share };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(bytes);
    }
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] WindowsWrap(byte[] key) =>
        ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] WindowsUnwrap(byte[] stored) =>
        ProtectedData.Unprotect(stored, Entropy, DataProtectionScope.CurrentUser);
}
