using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Vardy-Party/Client#589: the IP check relied on one site, so play was refused whenever that site did not answer. A second site
/// is asked. The verdict rules are the same whichever answered, and play is still refused when neither does.
/// </summary>
public sealed class VpnEgressCheckSiteFallbackTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private const string HostBody = """{"ip":"198.51.100.7","country":"Hostland","country_iso":"HL","asn":"AS64500"}""";
    private const string ExitBody = """{"ip":"203.0.113.9","city":"Testville","country":"XL","org":"AS64501 Example Transit"}""";

    // Unit: the second site's shape
    [Fact]
    public async Task TheFallbackSitesShape_GivesTheNetworkAndTheCountryCode()
    {
        // Arrange
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => ExitBody);
        await using var _ = app;
        var probe = ProbeFor(url + "/down", url + "/echo");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("203.0.113.9", result.Ip);
        Assert.Equal("AS64501", result.Asn);
        Assert.Equal("Example Transit", result.AsnOrg);
        Assert.Equal("XL", result.CountryIso);
    }

    [Fact]
    public async Task WhenNeitherSiteAnswers_TheFirstSitesFailureIsReported()
    {
        // Arrange
        var (app, url) = await StartAsync(
            map =>
            {
                map.MapGet("/down", () => Results.StatusCode(503));
                map.MapGet("/limited", () => Results.StatusCode(429));
            },
            () => ExitBody);
        await using var _ = app;
        var probe = ProbeFor(url + "/down", url + "/limited");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.Equal(503, result.StatusCode);
        Assert.False(result.NoAddressInFamily);
    }

    // Business rules, through the guard and the real probe: the first proxy-less read is the host, the next the exit.
    [Fact]
    public async Task TheFirstSiteDown_AnExitThatIsNotTheHost_IsVerified()
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, ExitBody]);
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => bodies.Dequeue());
        await using var _ = app;

        // Act
        var check = await GuardFor(url + "/down", url + "/echo").VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("203.0.113.9", check.Ip);
    }

    [Fact]
    public async Task TheFirstSiteDown_AnExitThatShowsTheHostsAddress_IsStillRefused()
    {
        // Arrange
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => HostBody);
        await using var _ = app;

        // Act
        var check = await GuardFor(url + "/down", url + "/echo").VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.SameAddressReason, check.Reason);
    }

    [Fact]
    public async Task BothSitesDown_ForTheExit_RefusesPlay()
    {
        // Arrange — the host is read once while the first site answers, then both sites stop answering.
        var firstAsks = 0;
        var (app, url) = await StartAsync(
            map =>
            {
                map.MapGet("/once", () => Interlocked.Increment(ref firstAsks) == 1
                    ? Results.Content(HostBody, "application/json")
                    : Results.StatusCode(503));
                map.MapGet("/down", () => Results.StatusCode(503));
            },
            () => ExitBody);
        await using var _ = app;

        // Act
        var check = await GuardFor(url + "/once", url + "/down").VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }

    // E2E: the first site is not listening at all, as a site that cannot be opened through an exit
    [Fact]
    public async Task ACheckSiteThatCannotBeOpened_DoesNotRefusePlay()
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, ExitBody]);
        var (app, url) = await StartAsync(_ => { }, () => bodies.Dequeue());
        await using var _ = app;
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var closedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        // Act
        var check = await GuardFor($"http://127.0.0.1:{closedPort}/json", url + "/echo")
            .VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("Testville", check.City);
    }

    private static async Task<(WebApplication App, string Base)> StartAsync(Action<WebApplication> map, Func<string> echo)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        app.MapGet("/echo", () => Results.Content(echo(), "application/json"));
        await app.StartAsync();
        return (app, app.Urls.First().TrimEnd('/'));
    }

    private static HttpVpnSelfTestProbe ProbeFor(string first, string fallback) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vpn:SelfTestProbeUrl"] = first,
            ["Vpn:SelfTestFallbackProbeUrl"] = fallback,
        }).Build());

    private static VpnEgressGuard GuardFor(string first, string fallback) =>
        new(ProbeFor(first, fallback), NullLogger<VpnEgressGuard>.Instance);
}
