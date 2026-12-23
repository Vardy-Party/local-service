using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VardyParty.LocalService.Compute;

public sealed record VpnStoredProfile(
    string Conf,
    string DeviceName,
    string ServerLabel,
    string Dns,
    bool Enabled,
    string? ListenHost,
    int? ListenPort,
    string? TunnelToken,
    bool OwnerKeepsKey = false,
    string? ExitCertSha256 = null);

/// <summary>
/// Result of reading the sealed profile. <see cref="Absent"/> is only a missing file.
/// A file that cannot be reached or unwrapped is <see cref="Unreadable"/> and must fail closed.
/// </summary>
public sealed record VpnProfileRead(VpnStoredProfile? Profile, bool Unreadable)
{
    public bool Absent => Profile is null && !Unreadable;

    public static VpnProfileRead Missing { get; } = new(null, false);

    public static VpnProfileRead SealedButUnreadable { get; } = new(null, true);
}

/// <summary>
/// Sealed Mullvad profile. Callers must not log <see cref="VpnStoredProfile.Conf"/>
/// or <see cref="VpnStoredProfile.TunnelToken"/>. The file is ciphertext. No user
/// account, including the account that uploaded the profile, is granted access.
/// </summary>
public sealed class VpnProfileStore(string filePath, IHostShareProtector protector, bool sealToService = true)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public string FilePath { get; } = filePath;

    public static string DefaultFilePath()
    {
        if (OperatingSystem.IsWindows())
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new InvalidOperationException("No machine data directory is available for the VPN profile.");
            }

            return Path.Combine(root, "VardyParty.LocalService", "vpn-profile.dat");
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return "/var/lib/vardyparty-local-service/vpn-profile.dat";
        }

        throw new PlatformNotSupportedException("VPN profile storage is not available on this platform.");
    }

    public VpnProfileRead Read()
    {
        // No File.Exists first: it also answers false when the file or its directory may not be read (issue 26).
        try
        {
            var json = Encoding.UTF8.GetString(protector.Unprotect(File.ReadAllBytes(FilePath)));
            var profile = JsonSerializer.Deserialize<VpnStoredProfile>(json, Json);
            if (profile is null || string.IsNullOrWhiteSpace(profile.Conf))
            {
                return VpnProfileRead.SealedButUnreadable;
            }

            return new VpnProfileRead(profile, false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return VpnProfileRead.Missing;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException
                                       or CryptographicException or FormatException or ArgumentException)
        {
            return VpnProfileRead.SealedButUnreadable;
        }
    }

    public void Save(VpnStoredProfile profile)
    {
        if (sealToService)
        {
            VpnProfileAccess.RequireServiceProcess();
        }

        var directory = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
            if (sealToService)
            {
                VpnProfileAccess.LockToService(directory);
            }
        }

        var json = JsonSerializer.Serialize(profile, Json);
        var plaintext = Encoding.UTF8.GetBytes(json);
        var protectedBytes = protector.Protect(plaintext);
        if (protectedBytes.AsSpan().SequenceEqual(plaintext))
        {
            throw new InvalidOperationException("VPN profile protector did not encrypt the conf.");
        }

        var temp = FilePath + ".tmp";
        try
        {
            WriteCiphertext(temp, protectedBytes);
            if (sealToService)
            {
                VpnProfileAccess.LockToService(temp);
            }

            File.Move(temp, FilePath, overwrite: true);
            if (sealToService)
            {
                VpnProfileAccess.LockToService(FilePath);
                if (!VpnProfileAccess.IsServiceAccountOnly(FilePath))
                {
                    File.Delete(FilePath);
                    throw new InvalidOperationException("VPN profile could not be sealed for the local-service account.");
                }
            }
        }
        catch
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            throw;
        }
    }

    private static void WriteCiphertext(string path, byte[] ciphertext)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, options);
        stream.Write(ciphertext);
    }

    public void Clear()
    {
        if (File.Exists(FilePath))
        {
            File.Delete(FilePath);
        }

        var temp = FilePath + ".tmp";
        if (File.Exists(temp))
        {
            File.Delete(temp);
        }
    }
}
