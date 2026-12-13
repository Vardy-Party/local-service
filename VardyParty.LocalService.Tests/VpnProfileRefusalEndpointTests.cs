using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The profile store is sealed to the local-service account. A service run from
/// source (or under a user) must answer the Client with a named refusal, not a bare
/// 500 that the Client can only show as "VPN request failed (500)".
/// </summary>
public sealed class VpnProfileRefusalEndpointTests : IClassFixture<VpnProfileRefusalEndpointTests.SealedStoreFactory>
{
    private static readonly string PrivateKey = Convert.ToBase64String(new byte[32]);
    private static readonly string PublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());

    private readonly HttpClient _client;

    public VpnProfileRefusalEndpointTests(SealedStoreFactory factory)
    {
        _client = factory.CreateClient();
    }

    [NotServiceProcessFact]
    public async Task PutProfile_WhenNotRunningAsTheServiceAccount_ReturnsANamedForbiddenRefusal()
    {
        // Arrange
        var conf = $"""
            [Interface]
            PrivateKey = {PrivateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {PublicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;

        // Act
        using var response = await _client.PutAsJsonAsync("/vpn/profile", new { conf, takeover = false });

        // Assert
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = doc.RootElement.GetProperty("error").GetString();
        Assert.StartsWith(VpnProfileAccess.NotServiceAccountMessage, error);
        Assert.Contains("installed service", error);
    }

    public sealed class SealedStoreFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "true");
            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            builder.ConfigureServices(services =>
            {
                // The real host seals the store to the service account; the test host
                // skips that. Put the sealing back so this behaves like the installed binary.
                services.RemoveAll<VpnProfileStore>();
                services.AddSingleton(sp => new VpnProfileStore(
                    Path.Combine(Path.GetTempPath(), "vardy-vpn-refusal-test", Guid.NewGuid().ToString("N"), "vpn-profile.dat"),
                    new VpnProfileProtector(sp.GetRequiredService<IVpnKeySeal>()),
                    sealToService: true));
            });
        }
    }
}
