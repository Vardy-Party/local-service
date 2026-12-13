using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tls;

/// <summary>
/// Keeps the LocalService TLS certificate on disk so its fingerprint is stable across
/// restarts. The PFX is sealed with the same <see cref="IHostShareProtector"/> as the
/// saved host-share credentials (ASP.NET Core Data Protection, DPAPI-wrapped keys on
/// Windows), the file is owner-only, and nothing is kept in source or in the package.
/// </summary>
/// <remarks>
/// A missing file creates a new certificate. A file that is present but confirmed
/// corrupt (it cannot be unsealed: different account, lost key ring, tampering, or no
/// ECDSA key) is replaced by a new certificate and logged: the fingerprint changes, so
/// every pinned client fails closed until its user trusts the new one. A transient
/// read failure (sharing violation, a briefly unavailable profile) is retried and, if
/// it still fails, leaves the file alone and serves an in-memory certificate for this
/// run so the next start can recover the same identity. Deleting the file is the
/// explicit way to rotate the identity.
/// </remarks>
public sealed class LocalServiceCertificateStore(
    string filePath,
    IHostShareProtector protector,
    ILogger<LocalServiceCertificateStore>? logger = null,
    TimeProvider? time = null) : IDisposable
{
    public const string Purpose = "VardyParty.LocalService.TlsCertificate.v1";

    /// <summary>Pauses between read attempts when <c>tls-cert.dat</c> is temporarily unreadable.</summary>
    public static readonly TimeSpan[] DefaultReadRetryDelays =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500)];

    private readonly object _gate = new();
    private X509Certificate2? _certificate;

    /// <summary>Tests set this to empty or zero so a stuck file fails quickly.</summary>
    internal TimeSpan[] ReadRetryDelays { get; set; } = DefaultReadRetryDelays;

    /// <summary>Tests replace this to avoid a real wait.</summary>
    internal Action<TimeSpan> Delay { get; set; } = static delay =>
    {
        if (delay > TimeSpan.Zero)
        {
            Thread.Sleep(delay);
        }
    };

    public string FilePath { get; } = filePath;

    /// <summary>True when this process generated the certificate (first start, rotation or unreadable file).</summary>
    public bool Generated { get; private set; }

    /// <summary>False when the certificate could not be written, so its fingerprint will change on restart.</summary>
    public bool Persisted { get; private set; }

    public static string DefaultFilePath(string hostSharePath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(hostSharePath)) ?? Path.GetTempPath();
        return Path.Combine(directory, "tls-cert.dat");
    }

    public X509Certificate2 Certificate
    {
        get
        {
            lock (_gate)
            {
                return _certificate ??= LoadOrCreate();
            }
        }
    }

    public string Sha256 => LocalServiceCertificate.Fingerprint(Certificate);

    /// <summary>Discards the saved identity and makes a new one (a new fingerprint).</summary>
    public X509Certificate2 Rotate()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
            if (File.Exists(FilePath))
            {
                File.Delete(FilePath);
            }

            return _certificate = LoadOrCreate();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _certificate?.Dispose();
            _certificate = null;
        }
    }

    private X509Certificate2 LoadOrCreate()
    {
        if (File.Exists(FilePath))
        {
            var existing = TryLoadExisting();
            if (existing.Certificate is { } loaded)
            {
                Persisted = true;
                Generated = false;
                return loaded;
            }

            if (existing.Corrupt)
            {
                logger?.LogWarning(existing.Error,
                    "TLS certificate file {Path} is corrupt or could not be unsealed; making a new certificate. "
                    + "Clients that pinned the old fingerprint will refuse this service until they trust the new one.",
                    FilePath);
            }
            else
            {
                logger?.LogError(existing.Error,
                    "TLS certificate file {Path} could not be read after retries; leaving it untouched and serving an in-memory certificate for this run. "
                    + "The fingerprint will change until the next start can read the file again.",
                    FilePath);
                Generated = true;
                Persisted = false;
                return LocalServiceCertificate.Create((time ?? TimeProvider.System).GetUtcNow());
            }
        }

        var created = LocalServiceCertificate.Create((time ?? TimeProvider.System).GetUtcNow());
        Generated = true;
        Persisted = TrySave(created);
        return created;
    }

    private readonly record struct LoadResult(X509Certificate2? Certificate, bool Corrupt, Exception? Error);

    private LoadResult TryLoadExisting()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var pfx = protector.Unprotect(File.ReadAllBytes(FilePath));
                var loaded = X509CertificateLoader.LoadPkcs12(pfx, (string?)null, X509KeyStorageFlags.Exportable);
                if (loaded.HasPrivateKey && loaded.GetECDsaPrivateKey() is { } key)
                {
                    key.Dispose();
                    return new LoadResult(loaded, Corrupt: false, Error: null);
                }

                loaded.Dispose();
                return new LoadResult(null, Corrupt: true, Error: null);
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
            {
                return new LoadResult(null, Corrupt: true, Error: ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReadRetryDelays.Length)
                {
                    return new LoadResult(null, Corrupt: false, Error: ex);
                }

                Delay(ReadRetryDelays[attempt]);
            }
        }
    }

    private bool TrySave(X509Certificate2 certificate)
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
                HostShareAcl.RestrictToCurrentUser(directory);
            }

            var sealedBytes = protector.Protect(certificate.Export(X509ContentType.Pkcs12));
            var temp = FilePath + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var stream = new FileStream(temp, options))
            {
                stream.Write(sealedBytes);
            }

            File.Move(temp, FilePath, overwrite: true);
            HostShareAcl.RestrictToCurrentUser(FilePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            logger?.LogError(ex,
                "Could not save the TLS certificate to {Path}. HTTPS will work, but the fingerprint will change on restart.",
                FilePath);
            return false;
        }
    }
}
