using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VardyParty.LocalService.Compute;
using VardyParty.LocalService.Discovery;
using VardyParty.LocalService.Tls;

namespace VardyParty.LocalService.Tests;

public sealed class LocalServiceTlsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vardy-tls-tests", Guid.NewGuid().ToString("N"));
    private readonly IDataProtectionProvider _keys = new EphemeralDataProtectionProvider();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string CertPath => Path.Combine(_directory, "tls-cert.dat");

    private LocalServiceCertificateStore NewStore(IDataProtectionProvider? keys = null) => new(
        CertPath,
        new DataProtectionHostShareProtector((keys ?? _keys).CreateProtector(LocalServiceCertificateStore.Purpose)));

    [Fact]
    public void Certificate_IsEcdsaP256_WithAFingerprintOfTheDer()
    {
        using var store = NewStore();

        var certificate = store.Certificate;

        using var key = certificate.GetECDsaPrivateKey();
        Assert.NotNull(key);
        Assert.Equal(256, key.KeySize);
        Assert.Equal(64, store.Sha256.Length);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(certificate.RawData)).ToLowerInvariant(), store.Sha256);
    }

    [Fact]
    public void Store_WhenRestarted_KeepsTheSameCertificateAndFingerprint()
    {
        string first;
        using (var store = NewStore())
        {
            first = store.Sha256;
            Assert.True(store.Generated);
            Assert.True(store.Persisted);
        }

        using var restarted = NewStore();

        Assert.Equal(first, restarted.Sha256);
        Assert.False(restarted.Generated);
        Assert.True(restarted.Certificate.HasPrivateKey);
    }

    [Fact]
    public void Store_SealsTheFile_SoItIsNotAReadablePfx()
    {
        using var store = NewStore();
        _ = store.Certificate;

        var bytes = File.ReadAllBytes(CertPath);

        Assert.ThrowsAny<CryptographicException>(() => X509CertificateLoader.LoadPkcs12(bytes, (string?)null));
    }

    [Fact]
    public void Store_WhenAReadThrowsIOException_LeavesTheFileAndServesInMemory()
    {
        string first;
        byte[] onDisk;
        using (var firstStore = NewStore())
        {
            first = firstStore.Sha256;
            onDisk = File.ReadAllBytes(CertPath);
        }

        var inner = new DataProtectionHostShareProtector(_keys.CreateProtector(LocalServiceCertificateStore.Purpose));
        var reads = 0;
        var protector = new DelegateHostShareProtector(
            inner.Protect,
            _ =>
            {
                reads++;
                throw new IOException("sharing violation");
            });
        using var store = new LocalServiceCertificateStore(CertPath, protector)
        {
            ReadRetryDelays = [TimeSpan.Zero, TimeSpan.Zero],
            Delay = _ => { }
        };

        var served = store.Sha256;

        Assert.NotEqual(first, served);
        Assert.True(store.Generated);
        Assert.False(store.Persisted);
        Assert.Equal(onDisk, File.ReadAllBytes(CertPath));
        Assert.True(reads >= 3, $"retried reads: {reads}");

        using var recovered = NewStore();
        Assert.Equal(first, recovered.Sha256);
        Assert.False(recovered.Generated);
    }

    [Fact]
    public void Store_WhenUnprotectThrowsCryptographicException_ReplacesTheFile()
    {
        string first;
        byte[] onDisk;
        using (var firstStore = NewStore())
        {
            first = firstStore.Sha256;
            onDisk = File.ReadAllBytes(CertPath);
        }

        var inner = new DataProtectionHostShareProtector(_keys.CreateProtector(LocalServiceCertificateStore.Purpose));
        var protector = new DelegateHostShareProtector(
            inner.Protect,
            _ => throw new CryptographicException("unseal failed"));
        using var store = new LocalServiceCertificateStore(CertPath, protector)
        {
            ReadRetryDelays = [],
            Delay = _ => { }
        };

        Assert.NotEqual(first, store.Sha256);
        Assert.True(store.Generated);
        Assert.True(store.Persisted);
        Assert.NotEqual(onDisk, File.ReadAllBytes(CertPath));
    }

    [Fact]
    public void Store_WhenTheFileCannotBeUnsealed_MakesANewCertificate()
    {
        string first;
        using (var store = NewStore())
        {
            first = store.Sha256;
        }

        using var other = NewStore(new EphemeralDataProtectionProvider());

        Assert.NotEqual(first, other.Sha256);
        Assert.True(other.Generated);
    }

    [Fact]
    public void Store_WhenTheFileIsGarbage_MakesANewCertificate()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(CertPath, [1, 2, 3, 4]);

        using var store = NewStore();

        Assert.Equal(64, store.Sha256.Length);
        Assert.True(store.Generated);
    }

    [Fact]
    public void Rotate_IsTheExplicitWayToChangeTheFingerprint()
    {
        using var store = NewStore();
        var before = store.Sha256;

        store.Rotate();

        Assert.NotEqual(before, store.Sha256);
        using var restarted = NewStore();
        Assert.Equal(store.Sha256, restarted.Sha256);
    }

    [Fact]
    public async Task Https_WithTheRightPin_IsServed_AndWithTheWrongPin_IsRefused()
    {
        using var store = NewStore();
        var httpPort = FreePort();
        var httpsPort = FreePort();
        await using var app = await StartAsync(store, httpPort, httpsPort);

        using var pinned = ClientPinnedTo(store.Sha256);
        using var good = await pinned.GetAsync($"https://127.0.0.1:{httpsPort}/health");

        Assert.Equal(HttpStatusCode.OK, good.StatusCode);

        using var wrong = ClientPinnedTo(new string('0', 64));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => wrong.GetAsync($"https://127.0.0.1:{httpsPort}/health"));
    }

    [Fact]
    public async Task Https_AfterARestart_PresentsTheSameCertificate()
    {
        var httpsPort = FreePort();
        string pin;
        using (var first = NewStore())
        {
            pin = first.Sha256;
            await using var app = await StartAsync(first, FreePort(), httpsPort);
        }

        using var second = NewStore();
        await using var restarted = await StartAsync(second, FreePort(), httpsPort);
        using var client = ClientPinnedTo(pin);

        using var response = await client.GetAsync($"https://127.0.0.1:{httpsPort}/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Http_StaysAvailableForOlderClients_AndLanHttpCanBeSwitchedOff()
    {
        using var store = NewStore();
        var httpPort = FreePort();
        await using (var app = await StartAsync(store, httpPort, FreePort(), httpEnabled: true))
        {
            using var plain = new HttpClient();
            using var response = await plain.GetAsync($"http://127.0.0.1:{httpPort}/health");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    [Fact]
    public async Task Http_WhenDisabledOnTheLan_StillListensOnLoopbackForRemoteCompute()
    {
        using var store = NewStore();
        var httpPort = FreePort();
        var httpsPort = FreePort();
        await using var app = await StartAsync(store, httpPort, httpsPort, httpEnabled: false, loopbackOnly: false);

        var addresses = app.Urls.ToArray();
        Assert.Contains(addresses, url =>
            url.Equals($"http://127.0.0.1:{httpPort}", StringComparison.OrdinalIgnoreCase)
            || url.Equals($"http://localhost:{httpPort}", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(addresses, url =>
            url.Contains($"0.0.0.0:{httpPort}", StringComparison.Ordinal)
            || url.Contains($"[::]:{httpPort}", StringComparison.Ordinal)
            || url.Contains($"+{httpPort}", StringComparison.Ordinal)
            || url.StartsWith($"http://*", StringComparison.OrdinalIgnoreCase));

        using var loopback = new HttpClient();
        using var response = await loopback.GetAsync($"http://127.0.0.1:{httpPort}/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void DiscoveryReply_AdvertisesHttpsPortAndFingerprint_OnlyWhenHttpsIsServed()
    {
        var withTls = new DiscoveryRuntimeState
        {
            HttpPort = 5019,
            HttpsPort = 5020,
            CertSha256 = () => new string('a', 64),
            HttpDeprecated = true,
            Capabilities = ["vpn"]
        };
        var plain = new DiscoveryRuntimeState { HttpPort = 5019, Capabilities = ["vpn"] };

        using var tls = JsonDocument.Parse(UdpDiscoveryService.BuildReply(withTls, "name", "id", 40129));
        using var legacy = JsonDocument.Parse(UdpDiscoveryService.BuildReply(plain, "name", "id", 40129));

        Assert.Equal(5020, tls.RootElement.GetProperty("httpsPort").GetInt32());
        Assert.Equal(new string('a', 64), tls.RootElement.GetProperty("certSha256").GetString());
        Assert.Equal(5019, tls.RootElement.GetProperty("httpPort").GetInt32());
        Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("httpsPort").ValueKind);
        Assert.Equal(JsonValueKind.Null, legacy.RootElement.GetProperty("certSha256").ValueKind);
    }

    [Fact]
    public void HttpsPorts_AreInsideTheFirewallRange_AndDistinctFromTheHttpPorts()
    {
        Assert.All(LocalServiceListeners.HttpsPorts, port => Assert.InRange(port, 5019, 5573));
        Assert.Empty(LocalServiceListeners.HttpsPorts.Intersect(VardyParty.LocalService.Client.Discovery.DiscoveryProtocol.HttpPorts));
    }

    private static HttpClient ClientPinnedTo(string sha256)
    {
        var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is not null
            && string.Equals(
                Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())),
                sha256,
                StringComparison.OrdinalIgnoreCase);
        return new HttpClient(handler);
    }

    private static async Task<WebApplication> StartAsync(
        LocalServiceCertificateStore store,
        int httpPort,
        int httpsPort,
        bool httpEnabled = true,
        bool loopbackOnly = true)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => LocalServiceListeners.Configure(
            kestrel, httpPort, httpsPort, httpEnabled, loopbackOnly, certificate: () => store.Certificate));
        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
        await app.StartAsync();
        return app;
    }

    private sealed class DelegateHostShareProtector(Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
        : IHostShareProtector
    {
        public byte[] Protect(byte[] plaintext) => protect(plaintext);

        public byte[] Unprotect(byte[] protectedPayload) => unprotect(protectedPayload);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

public sealed class LocalServiceHttpDeprecationTests
{
    [Fact]
    public async Task Http_WhenHttpsIsServed_CarriesTheDeprecationHeaders_AndHealthAdvertisesHttps()
    {
        await using var factory = new TlsServedFactory(httpsPort: 5020, certSha256: new string('b', 64));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.Equal("true", Assert.Single(response.Headers.GetValues("Deprecation")));
        Assert.Contains("deprecated", Assert.Single(response.Headers.GetValues("Warning")), StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(5020, doc.RootElement.GetProperty("httpsPort").GetInt32());
        Assert.Equal(new string('b', 64), doc.RootElement.GetProperty("certSha256").GetString());
        Assert.True(doc.RootElement.GetProperty("httpDeprecated").GetBoolean());
    }

    [Fact]
    public async Task Http_WhenNoHttpsIsServed_HasNoDeprecationHeaders()
    {
        await using var factory = new LocalServiceWebApplicationFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/health");

        Assert.False(response.Headers.Contains("Deprecation"));
        Assert.False(response.Headers.Contains("Warning"));
    }

    private sealed class TlsServedFactory(int httpsPort, string certSha256) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "true");
            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(new DiscoveryRuntimeState
                {
                    HttpPort = 5019,
                    HttpsPort = httpsPort,
                    CertSha256 = () => certSha256,
                    HttpDeprecated = true,
                    Capabilities = ["vpn"]
                });
            });
        }
    }
}
