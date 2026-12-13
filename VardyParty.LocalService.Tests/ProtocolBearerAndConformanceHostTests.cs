using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using VardyParty.LocalService.Auth;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// SRV-SEC-01 end to end in process: the real JWT bearer validation against a mock
/// Identity Provider whose signing keys are read from a local JWKS file (no metadata fetch).
/// </summary>
public sealed class ProtocolBearerValidationTests : IClassFixture<ProtocolBearerValidationTests.Host>, IDisposable
{
    private readonly Host _host;
    private readonly HttpClient _client;

    public ProtocolBearerValidationTests(Host host)
    {
        _host = host;
        _client = host.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private async Task<(HttpStatusCode Status, string Body)> GetVpnAsync(string? bearer)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/vpn");
        request.Headers.Add("X-Vardy-Connection", "bearer-test");
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var response = await _client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-01")]
    public async Task AValidViewerBearer_IsServed()
    {
        var (status, body) = await GetVpnAsync(_host.Mint());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"enabled\"", body, StringComparison.Ordinal);
    }

    public static TheoryData<string> InvalidBearers => new()
    {
        "expired",
        "wrong-audience",
        "wrong-issuer",
        "foreign-key",
        "no-viewer-role",
        "garbage",
        "missing",
    };

    [Theory]
    [MemberData(nameof(InvalidBearers))]
    [Trait("Protocol", "SRV-SEC-01")]
    public async Task EveryInvalidBearer_IsRefused_AndRevealsNoExitDetails(string kind)
    {
        var bearer = kind switch
        {
            "expired" => _host.Mint(lifetime: TimeSpan.FromHours(-1)),
            "wrong-audience" => _host.Mint(audience: "https://other.example.invalid"),
            "wrong-issuer" => _host.Mint(issuer: "https://other-idp.example.invalid/"),
            "foreign-key" => _host.Mint(foreignKey: true),
            "no-viewer-role" => _host.Mint(roles: ["someone-else"]),
            "garbage" => "not-a-jwt",
            _ => null,
        };

        var (status, body) = await GetVpnAsync(bearer);

        Assert.True(status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, kind + " got " + status);
        if (kind != "no-viewer-role")
        {
            Assert.Equal(HttpStatusCode.Unauthorized, status);
        }

        foreach (var field in new[] { "listenHost", "listenPort", "exitDevice", "exitCertSha256", "serverLabel", "tunnelToken" })
        {
            Assert.DoesNotContain(field, body, StringComparison.Ordinal);
        }
    }

    public sealed class Host : WebApplicationFactory<Program>
    {
        private const string Domain = "idp.example.invalid";
        private const string Audience = "https://api.example.invalid";
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "vp-bearer-" + Guid.NewGuid().ToString("N"));

        public Host()
        {
            Directory.CreateDirectory(_directory);
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_rsa.ExportParameters(false)) { KeyId = "k1" });
            JwksPath = Path.Combine(_directory, "jwks.json");
            File.WriteAllText(JwksPath, JsonSerializer.Serialize(new
            {
                keys = new[] { new { kty = jwk.Kty, use = "sig", kid = jwk.Kid, alg = SecurityAlgorithms.RsaSha256, n = jwk.N, e = jwk.E } }
            }));
        }

        public string JwksPath { get; }

        public string Mint(
            TimeSpan? lifetime = null,
            string audience = Audience,
            string issuer = "https://" + Domain + "/",
            string[]? roles = null,
            bool foreignKey = false)
        {
            var now = DateTime.UtcNow;
            var life = lifetime ?? TimeSpan.FromHours(1);
            var notBefore = life < TimeSpan.Zero ? now + life - TimeSpan.FromMinutes(10) : now.AddMinutes(-1);
            var claims = new List<Claim> { new("sub", "viewer-1") };
            claims.AddRange((roles ?? ["stream-viewer"]).Select(r => new Claim("roles", r)));
            SecurityKey key = foreignKey
                ? new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" }
                : new RsaSecurityKey(_rsa) { KeyId = "k1" };
            return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = issuer,
                Audience = audience,
                Subject = new ClaimsIdentity(claims),
                NotBefore = notBefore,
                IssuedAt = notBefore,
                Expires = now + life,
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            });
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "false");
            builder.UseSetting("Auth0:Domain", Domain);
            builder.UseSetting("Auth0:Audience", Audience);
            builder.UseSetting("Auth0:RequiredRole", "stream-viewer");
            builder.UseSetting(OfflineSigningKeys.ConfigurationKey, JwksPath);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                _rsa.Dispose();
                try
                {
                    Directory.Delete(_directory, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }
}

public sealed class OfflineSigningKeysTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoPath_MeansNoOfflineKeys(string? path) => Assert.Null(OfflineSigningKeys.Load(path));

    [Fact]
    public void AJwksFile_YieldsItsSigningKeys()
    {
        using var rsa = RSA.Create(2048);
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "k1" });
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { keys = new[] { new { kty = jwk.Kty, use = "sig", kid = jwk.Kid, n = jwk.N, e = jwk.E } } }));

            var keys = OfflineSigningKeys.Load(path);

            Assert.Equal("k1", Assert.Single(keys!).KeyId);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void AJwksFileWithNoKeys_IsRefused()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{"keys":[]}""");
            Assert.Throws<InvalidOperationException>(() => OfflineSigningKeys.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public sealed class ConformanceHostOptionsTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("Conformance:" + v.Key, v.Value)))
            .Build();

    [Fact]
    public void Off_UnlessEnabled() => Assert.Null(ConformanceHostOptions.FromConfiguration(Config(("HttpPort", "1"), ("HttpsPort", "2"))));

    [Fact]
    public void Enabled_ReadsPortsAndDataDirectory_LoopbackByDefault()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-conf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = ConformanceHostOptions.FromConfiguration(Config(
                ("Enabled", "true"), ("HttpPort", "40001"), ("HttpsPort", "40002"), ("DataDirectory", dir)));

            Assert.NotNull(options);
            Assert.Equal(40001, options.HttpPort);
            Assert.Equal(40002, options.HttpsPort);
            Assert.False(options.BindAllInterfaces);
            Assert.Equal(0, options.DiscoveryPort);
            Assert.True(Directory.Exists(options.DataDirectory));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir);
            }
        }
    }

    [Fact]
    public void BindAddressAny_AndADiscoveryPort_AreHonoured()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vp-conf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var options = ConformanceHostOptions.FromConfiguration(Config(
                ("Enabled", "true"), ("HttpPort", "40001"), ("HttpsPort", "40002"), ("DataDirectory", dir),
                ("BindAddress", "any"), ("DiscoveryPort", "40003")));

            Assert.True(options!.BindAllInterfaces);
            Assert.Equal(40003, options.DiscoveryPort);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir);
            }
        }
    }

    [Theory]
    [InlineData("0", "40002", "d", null, null)]
    [InlineData("40001", "40001", "d", null, null)]
    [InlineData("40001", "70000", "d", null, null)]
    [InlineData("40001", "40002", null, null, null)]
    [InlineData("40001", "40002", "d", "everywhere", null)]
    [InlineData("40001", "40002", "d", null, "-1")]
    public void InvalidSettings_AreRefused(string http, string https, string? dir, string? bind, string? discovery)
    {
        var dataDir = dir is null ? null : Path.Combine(Path.GetTempPath(), "vp-conf-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Throws<InvalidOperationException>(() => ConformanceHostOptions.FromConfiguration(Config(
                ("Enabled", "true"), ("HttpPort", http), ("HttpsPort", https), ("DataDirectory", dataDir),
                ("BindAddress", bind), ("DiscoveryPort", discovery))));
        }
        finally
        {
            if (dataDir is not null && Directory.Exists(dataDir))
            {
                Directory.Delete(dataDir);
            }
        }
    }
}
