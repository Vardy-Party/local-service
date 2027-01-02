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
public sealed class VpnEgressCheckSiteFallbackTests : IAsyncDisposable
{
    /// <summary>Stands in for the tunnel: it opens whatever the probe asks for on this machine.</summary>
    private readonly PopConnectProxy _tunnel = new(async (host, port, token) =>
    {
        var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(host, port, token);
            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    });

    private const string HostBody = """{"ip":"198.51.100.7","country":"Hostland","country_iso":"HL","asn":"AS64500"}""";
    private const string ExitBody = """{"ip":"203.0.113.9","city":"Testville","country":"XL","org":"AS64501 Example Transit"}""";

    private const string IPv6ExitBody = """{"ip":"2001:db8::9","country":"XL","org":"AS64501 Example Transit"}""";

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
        var check = await GuardFor(url + "/down", url + "/echo").VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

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
        var check = await GuardFor(url + "/down", url + "/echo").VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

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
        var check = await GuardFor(url + "/once", url + "/down").VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }

    // Unit: a site that answered and refused the exit has the last word
    [Fact]
    public async Task ASiteThatRefusesTheExit_IsNotOverruledByTheNextSite()
    {
        // Arrange
        var fallbackAsks = 0;
        var (app, url) = await StartAsync(
            map => map.MapGet("/fallback", () =>
            {
                Interlocked.Increment(ref fallbackAsks);
                return Results.Content("""{"ip":"203.0.113.9","mullvad_exit_ip":true}""", "application/json");
            }),
            () => """{"ip":"198.51.100.7","mullvad_exit_ip":false}""");
        await using var _ = app;

        // Act
        var result = await ProbeFor(url + "/echo", url + "/fallback")
            .ProbeAsync(new Uri(_tunnel.ProxyUrl), VpnEgressProbeMode.ProviderExitAssert, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.Equal("198.51.100.7", result.Ip);
        Assert.Equal(0, fallbackAsks);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"ip":7}""")]
    public async Task AnAnswerOfAnotherShape_AsksTheNextSite(string body)
    {
        // Arrange
        var (app, url) = await StartAsync(map => map.MapGet("/odd", () => Results.Content(body, "application/json")), () => ExitBody);
        await using var _ = app;

        // Act
        var result = await ProbeFor(url + "/odd", url + "/echo").ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("203.0.113.9", result.Ip);
    }

    // Business rule: the built-in sites are reached only through the tunnel, also when it drops between them
    [Fact]
    public async Task ATunnelThatDropsBetweenSites_NeverSendsTheNextSiteDirect()
    {
        // Arrange
        var opened = new List<string>();
        await using var proxy = new PopConnectProxy(
            (host, _, _) =>
            {
                lock (opened)
                {
                    opened.Add(host);
                }

                throw new IOException("vpn exit is offline");
            });
        var probe = new HttpVpnSelfTestProbe(new ConfigurationBuilder().Build());

        // Act
        var result = await probe.ProbeAsync(new Uri(proxy.ProxyUrl), VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.Null(result.Ip);
        var round = new[] { HttpVpnSelfTestProbe.GenericProbeUri.Host, HttpVpnSelfTestProbe.FallbackProbeUri.Host };
        Assert.Equal(round.Concat(round), opened);
    }

    [Fact]
    public async Task AnExitRefusedForTheHostsAddress_StaysRefusedWhenTheNextCheckGetsNoAnswer()
    {
        // Arrange — host, then the exit showing the host's address, then nothing answers.
        var bodies = new Queue<string>([HostBody, HostBody]);
        var (app, url) = await StartAsync(
            map => map.MapGet("/down", () => Results.StatusCode(503)),
            () => bodies.Count > 0 ? bodies.Dequeue() : "");
        await using var _ = app;
        var guard = GuardFor(url + "/down", url + "/echo");
        var refused = await guard.VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Act
        var later = await guard.VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(VpnEgressGuard.SameAddressReason, refused.Reason);
        Assert.False(later.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, later.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AHostAddressFromTheFallbackSite_WithTheExitsFamilyUnread_RefusesThatExit(bool noAddressInFamily)
    {
        // Arrange — the host answers on IPv4 from the fallback site, the exit on IPv6.
        var probe = new FallbackBaselineProbe(noAddressInFamily);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance);

        // Act
        var check = await guard.VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.BaselineUnavailableReason, check.Reason);
    }

    // Unit: which sites each read asks
    [Theory]
    [InlineData(null, 2)]
    [InlineData(System.Net.Sockets.AddressFamily.InterNetwork, 2)]
    [InlineData(System.Net.Sockets.AddressFamily.InterNetworkV6, 1)]
    public void TheBuiltInFallback_IsNotAskedForAnIPv6Read(System.Net.Sockets.AddressFamily? family, int sites)
    {
        // Arrange
        var probe = new HttpVpnSelfTestProbe(new ConfigurationBuilder().Build());

        // Act
        var asked = probe.ResolveProbeUris(VpnEgressProbeMode.Generic, family);

        // Assert
        Assert.Equal(sites, asked.Count);
        Assert.Equal(HttpVpnSelfTestProbe.GenericProbeUri, asked[0]);
    }

    // Business rule, through the real probe: both sites are IPv4 addresses here, so the forced-IPv6 read finds "no address".
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstSiteDown_ANoIPv6AddressAnswer_DoesNotLetAnIPv6ExitPass(bool connectionRefused)
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, IPv6ExitBody]);
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => bodies.Dequeue());
        await using var _ = app;
        var first = connectionRefused ? $"http://127.0.0.1:{ClosedPort()}/json" : url + "/down";
        var guard = new VpnEgressGuard(
            new ThroughTunnel(ProbeFor(first, url + "/echo"), new Uri(_tunnel.ProxyUrl)), NullLogger<VpnEgressGuard>.Instance);

        // Act
        var check = await guard.VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.BaselineUnavailableReason, check.Reason);
    }

    // E2E: the same through the real host and /vpn/self-test
    [Fact]
    public async Task TheSelfTest_WithTheFirstSiteDown_RefusesAnIPv6ExitWhoseHostFamilyIsUnknown()
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, IPv6ExitBody]);
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => bodies.Dequeue());
        await using var _ = app;
        var connection = "check-site-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(
            connection, new ThroughTunnel(ProbeFor(url + "/down", url + "/echo"), new Uri(_tunnel.ProxyUrl)));
        await using var host = factory;
        using var tunnel = socket;
        using var request = RealHostVpnFixture.Request(HttpMethod.Post, "/vpn/self-test", connection);

        // Act
        using var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains(VpnEgressGuard.BaselineUnavailableReason, await response.Content.ReadAsStringAsync());
    }

    // E2E: the real host, the real /vpn/self-test and the real probe
    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.BadGateway)]
    public async Task TheSelfTest_WithTheFirstSiteDown_PassesOnlyWhenTheNextOneAnswers(bool nextAnswers, HttpStatusCode expected)
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, ExitBody]);
        var (app, url) = await StartAsync(map => map.MapGet("/down", () => Results.StatusCode(503)), () => bodies.Dequeue());
        await using var _ = app;
        var connection = "check-site-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(
            connection, new ThroughTunnel(ProbeFor(url + "/down", url + (nextAnswers ? "/echo" : "/down")), new Uri(_tunnel.ProxyUrl)));
        await using var host = factory;
        using var tunnel = socket;
        using var request = RealHostVpnFixture.Request(HttpMethod.Post, "/vpn/self-test", connection);

        // Act
        using var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(expected, response.StatusCode);
    }

    // Unit: two location databases
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void TheHostsNetworkInAnotherCountry_PassesOnlyWhenOneSiteAnsweredBoth(bool hostFromFallback, bool exitFromFallback, bool verified)
    {
        // Arrange
        var host = new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "HL", null, Asn: "AS64500", CountryIso: "HL", FromFallbackSite: hostFromFallback);
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "XL", null, Asn: "AS64500", CountryIso: "XL", FromFallbackSite: exitFromFallback);

        // Act
        var check = VpnEgressGuard.Judge(exit, null, host, "TV", DateTimeOffset.UnixEpoch);

        // Assert
        Assert.Equal(verified, check.Verified);
        Assert.Equal(verified ? null : VpnEgressGuard.SameNetworkReason, check.Reason);
    }

    // Business rule, through the real probe: the host is read from the second site, the exit from the first
    [Fact]
    public async Task AnExitOnTheHostsNetwork_ThatTheOtherSitePlacesElsewhere_IsRefused()
    {
        // Arrange
        var (app, url) = await StartSameNetworkAsync();
        await using var _ = app;
        var guard = new VpnEgressGuard(
            new ThroughTunnel(ProbeFor(url + "/once-down", url + "/echo"), new Uri(_tunnel.ProxyUrl)), NullLogger<VpnEgressGuard>.Instance);

        // Act
        var check = await guard.VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.SameNetworkReason, check.Reason);
    }

    // E2E: the same through the real host and /vpn/self-test
    [Fact]
    public async Task TheSelfTest_RefusesAnExitOnTheHostsNetwork_ThatTheOtherSitePlacesElsewhere()
    {
        // Arrange
        var (app, url) = await StartSameNetworkAsync();
        await using var _ = app;
        var connection = "check-site-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(
            connection, new ThroughTunnel(ProbeFor(url + "/once-down", url + "/echo"), new Uri(_tunnel.ProxyUrl)));
        await using var host = factory;
        using var tunnel = socket;
        using var request = RealHostVpnFixture.Request(HttpMethod.Post, "/vpn/self-test", connection);

        // Act
        using var response = await client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Contains(VpnEgressGuard.SameNetworkReason, await response.Content.ReadAsStringAsync());
    }

    // Business rule: the host's IPv6 address stays known over a refresh that cannot read it, for as long as a baseline is reused
    [Theory]
    [InlineData(31, "2001:db8::7", VpnEgressGuard.SameAddressReason)]
    [InlineData(31, "2001:db8::9", null)]
    [InlineData(61, "2001:db8::9", VpnEgressGuard.BaselineUnavailableReason)]
    public async Task TheKnownOtherFamilyAddress_IsKeptOverAReadThatGetsNothing(int minutesLater, string exitIp, string? reason)
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new RefreshProbe(exitIp);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.FirstSiteDown = true;
        clock.Now += TimeSpan.FromMinutes(31);
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.Now += TimeSpan.FromMinutes(minutesLater - 31);

        // Act
        var check = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(reason, check.Reason);
    }

    // E2E: the first site is not listening at all, as a site that cannot be opened through an exit
    [Fact]
    public async Task ACheckSiteThatCannotBeOpened_DoesNotRefusePlay()
    {
        // Arrange
        var bodies = new Queue<string>([HostBody, ExitBody]);
        var (app, url) = await StartAsync(_ => { }, () => bodies.Dequeue());
        await using var _ = app;
        var closedPort = ClosedPort();

        // Act
        var check = await GuardFor($"http://127.0.0.1:{closedPort}/json", url + "/echo")
            .VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("Testville", check.City);
    }

    private static int ClosedPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public ValueTask DisposeAsync() => _tunnel.DisposeAsync();

    /// <summary>The real probe, with the host's session proxy swapped for one the test can carry.</summary>
    private sealed class ThroughTunnel(IVpnSelfTestProbe probe, Uri tunnel) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            probe.ProbeAsync(proxyUrl is null ? null : tunnel, mode, cancellationToken);

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken) =>
            probe.ProbeDirectAsync(family, cancellationToken);
    }

    private const string Proxy = "http://127.0.0.1:3128";

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A dual-stack host whose first site then stops answering it, on both families.</summary>
    private sealed class RefreshProbe(string exitIp) : IVpnSelfTestProbe
    {
        public bool FirstSiteDown { get; set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null
                ? new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "HL", null, Asn: "AS64500", CountryIso: "HL", FromFallbackSite: FirstSiteDown)
                : new VpnSelfTestProbeResult(true, true, exitIp, null, null, "XL", null, Asn: "AS64501", CountryIso: "XL"));

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken) =>
            Task.FromResult(FirstSiteDown
                ? new VpnSelfTestProbeResult(false, false, null, null, null, null, "no answer")
                : new VpnSelfTestProbeResult(true, false, "2001:db8::7", null, null, "HL", null));
    }

    /// <summary>The first site fails once (the host's read), then answers the exit; the second places the host's network elsewhere.</summary>
    private static Task<(WebApplication App, string Base)> StartSameNetworkAsync()
    {
        var asks = 0;
        return StartAsync(
            map => map.MapGet("/once-down", () => Interlocked.Increment(ref asks) == 1
                ? Results.StatusCode(503)
                : Results.Content("""{"ip":"203.0.113.9","country":"Testland","country_iso":"XL","asn":"AS64500"}""", "application/json")),
            () => HostBody);
    }

    private sealed class FallbackBaselineProbe(bool noAddressInFamily) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null
                ? new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "HL", null, Asn: "AS64500", CountryIso: "HL", FromFallbackSite: true)
                : new VpnSelfTestProbeResult(true, true, "2001:db8::9", null, null, "XL", null, Asn: "AS64501", CountryIso: "XL"));

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken) =>
            Task.FromResult(new VpnSelfTestProbeResult(false, false, null, null, null, null, "no answer", NoAddressInFamily: noAddressInFamily));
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
