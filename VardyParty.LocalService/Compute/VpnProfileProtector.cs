using System.Security.Cryptography;

namespace VardyParty.LocalService.Compute;

public interface IVpnKeySeal
{
    byte[] GetKey();
}

/// <summary>
/// AES-GCM for the Mullvad profile. The key is not written into the profile file
/// and is not derived from the account that uploaded the profile.
/// </summary>
public sealed class VpnProfileProtector(IVpnKeySeal seal) : IHostShareProtector
{
    public const string Purpose = "VardyParty.LocalService.VpnProfile.v1";
    private const byte Version = 1;

    public byte[] Protect(byte[] plaintext)
    {
        var key = seal.GetKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, tagSizeInBytes: 16))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }

        var payload = new byte[4 + 1 + nonce.Length + tag.Length + ciphertext.Length];
        payload[0] = (byte)'V';
        payload[1] = (byte)'P';
        payload[2] = (byte)'N';
        payload[3] = (byte)'G';
        payload[4] = Version;
        nonce.CopyTo(payload.AsSpan(5));
        tag.CopyTo(payload.AsSpan(17));
        ciphertext.CopyTo(payload.AsSpan(33));
        return payload;
    }

    public byte[] Unprotect(byte[] protectedPayload)
    {
        if (protectedPayload.Length < 33
            || protectedPayload[0] != (byte)'V'
            || protectedPayload[1] != (byte)'P'
            || protectedPayload[2] != (byte)'N'
            || protectedPayload[3] != (byte)'G'
            || protectedPayload[4] != Version)
        {
            throw new CryptographicException("VPN profile payload is not sealed.");
        }

        var nonce = protectedPayload.AsSpan(5, 12);
        var tag = protectedPayload.AsSpan(17, 16);
        var ciphertext = protectedPayload.AsSpan(33);
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(seal.GetKey(), tagSizeInBytes: 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }
}

/// <summary>In-memory key for the test host. Production uses <see cref="VpnKeySeal"/>.</summary>
public sealed class EphemeralVpnKeySeal : IVpnKeySeal
{
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public byte[] GetKey() => _key;
}

public static class VpnKeySeal
{
    public static IVpnKeySeal CreateForHost()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsServiceVpnKeySeal();
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            return new UnixServiceVpnKeySeal();
        }

        throw new PlatformNotSupportedException("VPN profile storage is not available on this platform.");
    }
}

public sealed class WindowsServiceVpnKeySeal : IVpnKeySeal
{
    public static readonly string KeyPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "VardyParty.LocalService",
        "vpn-key.bin");

    private static readonly byte[] Entropy = "VardyParty.LocalService.VpnProfile.v1"u8.ToArray();

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public byte[] GetKey()
    {
        VpnProfileAccess.RequireServiceProcess();
        var directory = Path.GetDirectoryName(KeyPath)
            ?? throw new InvalidOperationException("VPN profile key directory is missing.");
        Directory.CreateDirectory(directory);
        VpnProfileAccess.LockToService(directory);
        if (!File.Exists(KeyPath))
        {
            var created = RandomNumberGenerator.GetBytes(32);
            var sealedKey = ProtectedData.Protect(created, Entropy, DataProtectionScope.CurrentUser);
            Write(KeyPath, sealedKey);
            VpnProfileAccess.LockToService(KeyPath);
            return created;
        }

        var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(KeyPath), Entropy, DataProtectionScope.CurrentUser);
        if (plaintext.Length != 32)
        {
            throw new CryptographicException("VPN profile key is not sealed.");
        }

        return plaintext;
    }

    private static void Write(string path, byte[] ciphertext)
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        using var stream = new FileStream(path, options);
        stream.Write(ciphertext);
    }
}

/// <summary>
/// AES key for the Unix profile. The key file lives outside the profile directory
/// and is owned by <see cref="VpnProfileAccess.ServiceAccountName"/> at mode 0600.
/// </summary>
public sealed class UnixServiceVpnKeySeal : IVpnKeySeal
{
    public const string DirectoryPath = "/var/lib/vardyparty-local-service-key";
    public const string KeyPath = DirectoryPath + "/vpn.key";

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public byte[] GetKey()
    {
        VpnProfileAccess.RequireServiceProcess();
        Directory.CreateDirectory(DirectoryPath);
        VpnProfileAccess.LockToService(DirectoryPath);
        if (!File.Exists(KeyPath))
        {
            var created = RandomNumberGenerator.GetBytes(32);
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            };
            using (var stream = new FileStream(KeyPath, options))
            {
                stream.Write(created);
            }

            VpnProfileAccess.LockToService(KeyPath);
            return created;
        }

        var key = File.ReadAllBytes(KeyPath);
        if (key.Length != 32)
        {
            throw new CryptographicException("VPN profile key is not sealed.");
        }

        return key;
    }
}
