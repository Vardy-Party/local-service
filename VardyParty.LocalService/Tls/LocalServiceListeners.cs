using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace VardyParty.LocalService.Tls;

/// <summary>
/// Kestrel listeners. HTTPS is the transport clients should use. Plain HTTP stays for one
/// release for older clients that do not know HTTPS yet and is marked deprecated
/// (see <see cref="DeprecationHeader"/>). Kestrel owns the sockets, so Windows needs no
/// http.sys URL ACL or certificate binding; the existing 5019-5573 firewall range covers
/// every port below.
/// </summary>
public static class LocalServiceListeners
{
    /// <summary>One HTTPS port per HTTP port, all inside the firewall range 5019-5573.</summary>
    public static readonly int[] HttpsPorts = [5020, 5138, 5274, 5418, 5572];

    public const string DeprecationHeader = "Deprecation";

    public const string DeprecationWarning =
        "299 VardyParty \"Plain HTTP to LocalService is deprecated and will be removed; use HTTPS on the httpsPort from discovery.\"";

    public static int SelectHttpsPort(int httpPort, Func<int, bool> isAvailable) =>
        HttpsPorts.Where(port => port != httpPort).FirstOrDefault(isAvailable);

    public static void Configure(
        KestrelServerOptions options,
        int httpPort,
        int httpsPort,
        bool httpEnabled,
        bool loopbackOnly,
        Func<X509Certificate2> certificate)
    {
        var address = loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
        if (httpEnabled)
        {
            options.Listen(address, httpPort);
        }
        else
        {
            // LAN HTTP is off. Loopback stays so ComputeHostAgent can still relay
            // guest requests to http://127.0.0.1:{httpPort}.
            options.Listen(IPAddress.Loopback, httpPort);
        }

        if (httpsPort > 0)
        {
            var serverCertificate = certificate();
            options.Listen(address, httpsPort, listen =>
            {
                listen.Protocols = HttpProtocols.Http1;
                listen.UseHttps(new HttpsConnectionAdapterOptions
                {
                    ServerCertificate = serverCertificate,
                    SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificateMode = ClientCertificateMode.NoCertificate
                });
            });
        }
    }
}
