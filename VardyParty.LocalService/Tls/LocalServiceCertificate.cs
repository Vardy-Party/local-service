using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace VardyParty.LocalService.Tls;

/// <summary>
/// The LocalService TLS identity. Self-generated ECDSA P-256, valid for 20 years.
/// Nothing trusts it by chain or by date: clients pin the SHA-256 of
/// <see cref="X509Certificate2.RawData"/>, so validity only has to outlast the install.
/// </summary>
public static class LocalServiceCertificate
{
    public const string DnsName = "vardy-party-local-service";

    public static readonly TimeSpan Validity = TimeSpan.FromDays(365 * 20);

    public static X509Certificate2 Create(DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={DnsName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1", "Server Authentication")], critical: false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(DnsName);
        request.CertificateExtensions.Add(names.Build());
        using var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.Add(Validity));
        // Round-trip through PFX so the returned certificate owns its key. Windows Schannel
        // cannot use an ephemeral key set as a server key, so the default key set is used.
        return X509CertificateLoader.LoadPkcs12(
            cert.Export(X509ContentType.Pkcs12), (string?)null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Lowercase hex SHA-256 of the certificate DER: the value clients pin.</summary>
    public static string Fingerprint(X509Certificate certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())).ToLowerInvariant();
}
