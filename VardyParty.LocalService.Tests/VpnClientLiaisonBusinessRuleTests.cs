using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Business-rule / end-to-end tests for how a client works with LocalService to use the VPN.
/// In-process harness: a real LocalService host (TestServer), a fake carrier on
/// <c>/vpn/tunnel</c> (the exit device: TV/Android or Windows), two IP echo servers (what the
/// internet sees from the exit, and from this host directly) and the real loopback proxy.
/// Runs in CI: no network, no browser, no WireGuard.
/// </summary>
[CollectionDefinition(nameof(VpnLiaisonHarnessCollection), DisableParallelization = true)]
public sealed class VpnLiaisonHarnessCollection;

/// <remarks>
/// Runs on its own, after the parallel tests: each test drives a real host, loopback sockets and
/// a WebSocket relay, and under the full parallel suite xUnit's limited test threads starved the
/// relay's continuations until the 60s timeout (seen as random 60s timeouts, 1 ms durations).
/// </remarks>
[Collection(nameof(VpnLiaisonHarnessCollection))]
public sealed class VpnClientLiaisonBusinessRuleTests
{
    private const string ListenHost = "192.168.55.20";
    private const string TvConnection = "tv-client-1";
    private const string WindowsConnection = "windows-msi";
    private const string PlayPath = "/play/https%3A%2F%2Fstreams.example%2Flive";

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-02")]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VpnOn_PlayGoesThroughTheExitAndTheEgressIsProvenToBeTheExits()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);

        // Act
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);

        // Assert: past the VPN gate and the egress proof (the test host has no V1 plugin).
        Assert.Equal("play plugin not registered", await ErrorOf(play));
        Assert.Contains(carrier.Opens, o => o.Host == EchoProbe.EchoHost);
        Assert.True(h.ExitEcho.Requests > 0);
        using var vpn = await h.GetVpnAsync(TvConnection);
        var egress = vpn.RootElement.GetProperty("egress");
        Assert.True(egress.GetProperty("verified").GetBoolean());
        Assert.Equal(VpnHarness.ExitIp, egress.GetProperty("ip").GetString());
        Assert.Contains(vpn.RootElement.GetProperty("relayHosts").EnumerateArray(),
            r => r.GetProperty("host").GetString() == EchoProbe.EchoHost && r.GetProperty("opened").GetInt32() > 0);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VpnOn_WhenTheExitLeaksTheHostsOwnAddress_PlayFailsClosed()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token, leakToHost: true);
        await h.MarkReadyAsync(TvConnection, token);

        // Act
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("vpn egress not verified", await ErrorOf(play));
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-01")]
    public async Task VpnWanted_ExitOffline_FailsClosedAndNeverGoesDirect()
    {
        await using var h = await VpnHarness.StartAsync();
        await h.EnableAsync(TvConnection);

        // Act: no carrier attached (the exit device's tunnel is down).
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);
        using var mp = await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = "https://streams.example/live" });

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(play));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mp.StatusCode);
        Assert.Equal(0, h.HostEcho.Requests);
        Assert.Equal(0, h.ExitEcho.Requests);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-OFF-01")]
    public async Task VpnOffFlag_IsServedDirect_EvenWhileAnotherDevicesClaimIsOffline()
    {
        await using var h = await VpnHarness.StartAsync();
        await h.EnableAsync(TvConnection);

        // Act: a device with Use VPN off sends X-Vardy-Vpn: 0.
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection, vpnOff: true);

        // Assert: not refused by the VPN gate.
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("play plugin not registered", await ErrorOf(play));
    }

    private const string NoProfileError = "no vpn profile on this local-service";
    private const string V2Page = "https://streams.example/live";

    /// <summary>
    /// Business rule (Jon, 2026-12-15): when the Client wants VPN, every /v2 and /play request goes
    /// through the VPN exit or is refused with a 503. Never direct. A LocalService with no VPN profile
    /// at all used to serve it on the PC's own network.
    /// </summary>
    [Theory(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task WhenTheClientWantsVpn_AndThisLocalServiceHasNoProfile_NoRequestIsEverServedDirect(string route)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();

        // Act: header absent = the Client wants VPN; this LocalService has never stored a profile.
        using var response = route == "/play"
            ? await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection)
            : await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = V2Page });

        // Assert: refused before the plugin is looked up (the plugin would have got a null proxy), nothing left this host.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(NoProfileError, await ErrorOf(response));
        Assert.Equal(0, h.HostEcho.Requests);
        Assert.Equal(0, h.ExitEcho.Requests);
    }

    [Theory(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("yes")]
    public async Task WhenTheVpnHeaderIsAnythingButZero_TheClientStillWantsVpn_AndIsRefusedWithoutAProfile(string header)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();

        // Act
        using var request = new HttpRequestMessage(HttpMethod.Get, PlayPath);
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", TvConnection);
        request.Headers.TryAddWithoutValidation(VpnPlaybackGate.ClientVpnHeader, header);
        using var response = await h.Client.SendAsync(request);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(NoProfileError, await ErrorOf(response));
    }

    [Theory(Timeout = 60000)]
    [Trait("Protocol", "SRV-OFF-01")]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData("/play", "play plugin not registered")]
    [InlineData("/v2", "v2 plugin not registered")]
    public async Task WhenTheClientSendsVpnOff_AndThereIsNoProfile_TheRequestStillGoesDirect(string route, string expectedPluginError)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();

        // Act: X-Vardy-Vpn: 0 (Use VPN off on the device).
        using var response = route == "/play"
            ? await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection, vpnOff: true)
            : await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = V2Page }, vpnOff: true);

        // Assert: past the gate, at the plugin lookup (the test host has no plugins).
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedPluginError, await ErrorOf(response));
    }

    [Theory(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData("/play", "play plugin not registered")]
    [InlineData("/v2", "v2 plugin not registered")]
    public async Task WhenTheClientWantsVpn_AndTheExitIsReady_TheRequestGoesThroughTheExit(string route, string expectedPluginError)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);

        // Act
        using var response = route == "/play"
            ? await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection)
            : await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = V2Page });

        // Assert: past the gate and the egress proof. The test host has no plugin, so what the plugin
        // would be handed cannot be observed here; the exit proxy itself is asserted in
        // VpnPlaybackGateTests.Open_WhenTheClientWantsVpn_AndTheExitIsReady_HandsOutTheExitProxy, and
        // the traffic through the exit by the egress probe below.
        Assert.Equal(expectedPluginError, await ErrorOf(response));
        Assert.Contains(carrier.Opens, o => o.Host == EchoProbe.EchoHost);
        Assert.True(h.ExitEcho.Requests > 0);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    public async Task WhenTheClientWantsVpn_AndTheStoredProfileIsDisabled_NoRequestIsServedDirect()
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        using (var disable = await h.SendAsync(HttpMethod.Post, "/vpn/disable", TvConnection, body: new { takeover = false }, tunnelToken: token))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        // Act: the profile is stored but off; the Client still wants VPN.
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);
        using var mp = await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = V2Page });

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(play));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mp.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(mp));
        Assert.Equal(0, h.HostEcho.Requests);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    public async Task WhenTheClientWantsVpn_AndTheStoredProfileIsUnreadable_NoRequestIsServedDirect()
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();
        await h.EnableAsync(TvConnection);
        File.WriteAllBytes(h.ProfilePath, [1, 2, 3, 4]);

        // Act
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);
        using var mp = await h.SendAsync(HttpMethod.Post, "/v2", TvConnection, body: new { pageUrl = V2Page });

        // Assert: told the profile is the problem, not that there is none.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(play));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mp.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(mp));
        Assert.Equal(0, h.HostEcho.Requests);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    public async Task WhenTheStoredProfileCannotBeOpened_TheHostSaysOffline_NotThatItNeverHadOne()
    {
        // Arrange — the file cannot be opened at all, which File.Exists reports as absent (issue 26)
        await using var h = await VpnHarness.StartAsync();
        Directory.CreateDirectory(h.ProfilePath);

        // Act
        using var play = await h.SendAsync(HttpMethod.Get, PlayPath, TvConnection);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal("vpn exit is offline", await ErrorOf(play));
        Assert.Equal(0, h.HostEcho.Requests);
    }

    /// <summary>
    /// The compute-share relay: the host agent calls this host's own loopback /v2 and /play for a paired
    /// phone, with the pop-proxy set to the relay tunnel (egress is the phone, not this PC). The guest's
    /// headers are copied, so its "wants VPN" (header absent, or "1") must not make a host with no
    /// profile answer 503, and a relayed call must never be routed through this host's own exit.
    /// </summary>
    [Theory(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData("/play", "play plugin not registered", null, false)]
    [InlineData("/v2", "v2 plugin not registered", null, false)]
    [InlineData("/play", "play plugin not registered", "1", false)]
    [InlineData("/v2", "v2 plugin not registered", "1", false)]
    [InlineData("/play", "play plugin not registered", null, true)]
    [InlineData("/v2", "v2 plugin not registered", null, true)]
    public async Task WhenAPairedPhoneRelaysACall_TheHostDoesNotRefuseIt_AndDoesNotUseItsOwnExit(
        string route, string expectedPluginError, string? guestVpnHeader, bool hostHasAReadyExit)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync(loopbackCaller: true);
        await using var carrier = hostHasAReadyExit ? await h.StartReadyExitAsync() : null;
        var guestHeaders = guestVpnHeader is null
            ? """{"X-Vardy-Connection":"phone-guest-1","X-Vardy-Pop-Proxy":"http://127.0.0.1:9"}"""
            : $$"""{"X-Vardy-Connection":"phone-guest-1","X-Vardy-Vpn":"{{guestVpnHeader}}","X-Vardy-Pop-Proxy":"http://127.0.0.1:9"}""";
        using var guest = JsonDocument.Parse(guestHeaders);
        using var request = new HttpRequestMessage(route == "/play" ? HttpMethod.Get : HttpMethod.Post, route == "/play" ? PlayPath : route);
        ComputeGuestHeaders.Copy(request, guest.RootElement);
        ComputeGuestHeaders.AssignHostPopProxy(request, "http://127.0.0.1:4321");
        if (route == "/v2")
        {
            request.Content = JsonContent.Create(new { pageUrl = V2Page });
        }

        // Act
        using var response = await h.Client.SendAsync(request);

        // Assert: past the gate (the test host has no plugin), nothing left this host, the exit was not used.
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(expectedPluginError, await ErrorOf(response));
        Assert.Equal(0, h.HostEcho.Requests);
        Assert.Equal(0, h.ExitEcho.Requests);
        if (carrier is not null)
        {
            Assert.Empty(carrier.Opens);
        }
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-KEY-02")]
    public async Task ClaimRelease_NeedsTheTunnelToken_AndAfterReleaseOnlyAVpnOffClientIsDirect()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);

        // Act
        using var withoutToken = await h.SendAsync(HttpMethod.Post, "/vpn/disable", WindowsConnection, body: new { takeover = false });
        using var blocked = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection);
        using var withToken = await h.SendAsync(HttpMethod.Post, "/vpn/disable", TvConnection, body: new { takeover = false }, tunnelToken: token);
        using var afterWantingVpn = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection);
        using var after = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection, vpnOff: true);

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, withoutToken.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, withToken.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, afterWantingVpn.StatusCode);
        Assert.Equal("play plugin not registered", await ErrorOf(after));
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-KEY-01")]
    public async Task FirstHolderKeepsTheKey_ASecondDeviceCannotClaimWithoutTakeover()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection, ownerKeepsKey: true);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);

        // Act
        using var second = await h.SendAsync(HttpMethod.Post, "/vpn/enable", WindowsConnection,
            body: new { listenHost = "192.168.55.21", listenPort = 48733 });

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal(VpnSession.ExitInUseError, await ErrorOf(second));
        using var vpn = await h.GetVpnAsync(WindowsConnection);
        Assert.True(vpn.RootElement.GetProperty("ownerKeepsKey").GetBoolean());
        Assert.Equal(ListenHost, vpn.RootElement.GetProperty("listenHost").GetString());
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-FC-01")]
    [Trait("Protocol", "SRV-KEY-07")]
    public async Task WindowsPlaysThroughTheTvsExit_BlockedUntilItsOwnCarrierIsUp()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection, ownerKeepsKey: true);
        await using var tv = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);

        // Act 1: Windows wants VPN but has no carrier yet.
        using var before = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection);

        // Act 2: Windows attaches its carrier (it dials the TV's exit).
        await using var windows = await h.AttachCarrierAsync(WindowsConnection, token);
        using var after = await h.SendAsync(HttpMethod.Get, PlayPath, WindowsConnection);

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, before.StatusCode);
        Assert.Equal("play plugin not registered", await ErrorOf(after));
        Assert.Contains(windows.Opens, o => o.Host == EchoProbe.EchoHost);
        using var vpn = await h.GetVpnAsync(WindowsConnection);
        Assert.Equal(VpnHarness.ExitIp, vpn.RootElement.GetProperty("egress").GetProperty("ip").GetString());
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-OFF-01")]
    [Trait("Protocol", "SRV-FC-02")]
    public async Task PageProbeAndSegmentFetches_GoThroughTheExitWhenOn_AndDirectWhenOff()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);
        var session = h.Services.GetRequiredService<VpnSession>();
        var hub = h.Services.GetRequiredService<VpnTunnelHub>();

        // Act: VPN wanted -> the proxy the browser and the video probe are handed.
        var on = VpnPlaybackGate.Open(session, hub, TvConnection, clientWantsVpn: true);
        await using (on.Proxy)
        {
            using var http = ProbeLikeClient(on.Proxy!.ProxyUrl);
            var page = await http.GetStringAsync($"http://page.example:{h.ExitEcho.Port}/match");
            var playlist = await http.GetStringAsync($"http://cdn.example:8443/live.m3u8");
            var segment = await http.GetStringAsync($"http://cdn.example:8443/seg1.ts");

            // Assert (on)
            Assert.Contains(VpnHarness.ExitIp, page, StringComparison.Ordinal);
            Assert.Contains(VpnHarness.ExitIp, playlist, StringComparison.Ordinal);
            Assert.Contains(VpnHarness.ExitIp, segment, StringComparison.Ordinal);
        }

        var off = VpnPlaybackGate.Open(session, hub, TvConnection, clientWantsVpn: false);

        // Assert
        Assert.False(on.Offline);
        Assert.Contains(carrier.Opens, o => o.Host == "cdn.example" && o.Port == 8443);
        Assert.Contains(carrier.Opens, o => o.Host == "page.example");
        Assert.False(off.Offline);
        Assert.Null(off.Proxy);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-SEC-05")]
    public async Task ExitProxy_RefusesPrivilegedServicePorts_AndCountsIt()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token);
        await h.MarkReadyAsync(TvConnection, token);
        var hub = h.Services.GetRequiredService<VpnTunnelHub>();
        await using var proxy = hub.CreateProxy(TvConnection);

        // Act
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT mail.example:25 HTTP/1.1\r\nHost: mail.example:25\r\n\r\n"));
        var buffer = new byte[64];
        var read = await stream.ReadAsync(buffer);

        // Assert
        Assert.Contains("403", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        Assert.DoesNotContain(carrier.Opens, o => o.Host == "mail.example");
        Assert.Equal(1, hub.RelayStats.Snapshot()["mail.example"].Rejected);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-RLY-02")]
    public async Task ExitRefusingAHost_AnswersBadGateway_AndCountsTheFailure()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token, refuseHost: "liveverse.example");
        await h.MarkReadyAsync(TvConnection, token);
        var hub = h.Services.GetRequiredService<VpnTunnelHub>();
        await using var proxy = hub.CreateProxy(TvConnection);

        // Act
        using var http = ProbeLikeClient(proxy.ProxyUrl);
        var error = await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync("https://liveverse.example/?p=3334"));

        // Assert
        Assert.NotNull(error);
        Assert.Equal(1, hub.RelayStats.Snapshot()["liveverse.example"].Failed);
    }

    [Theory(Timeout = 60000)]
    [InlineData("dns", ": DNS lookup failed)")]
    [InlineData("no-route", ": no route to host)")]
    [InlineData("see https://elsewhere.example/why", ": reason not recognised)")]
    [InlineData(null, "stream.example:443)")]
    [Trait("Protocol", "SRV-RLY-02")]
    public async Task ExitSayingWhyItCouldNotOpenAHost_IsLoggedWithThatReason(string? sent, string expected)
    {
        // Arrange
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);
        await using var carrier = await h.AttachCarrierAsync(TvConnection, token, refuseHost: "stream.example", refuseReason: sent);
        await h.MarkReadyAsync(TvConnection, token);
        var hub = h.Services.GetRequiredService<VpnTunnelHub>();
        await using var proxy = hub.CreateProxy(TvConnection);

        // Act
        using var http = ProbeLikeClient(proxy.ProxyUrl);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => http.GetStringAsync("https://stream.example/live.m3u8"));

        // Assert
        var line = Assert.Single(h.Trace.Text.Split('\n'), l => l.Contains("[VpnProxy] open stream.example:443 failed", StringComparison.Ordinal));
        Assert.Contains("vpn exit could not open stream.example:443", line, StringComparison.Ordinal);
        Assert.Contains(expected, line, StringComparison.Ordinal);
        Assert.DoesNotContain("elsewhere.example", line, StringComparison.Ordinal);
    }

    [Fact(Timeout = 60000)]
    [Trait("Protocol", "SRV-KEY-06")]
    public async Task ExitStage_OnlyTheOwnerMaySetIt_AndEveryDeviceSeesIt_UntilTheClaimEnds()
    {
        await using var h = await VpnHarness.StartAsync();
        var token = await h.EnableAsync(TvConnection);

        // Act
        using var wrong = await h.SendAsync(HttpMethod.Post, "/vpn/stage", WindowsConnection, body: new { stage = "connected" }, tunnelToken: "not-the-token");
        using var unknown = await h.SendAsync(HttpMethod.Post, "/vpn/stage", TvConnection, body: new { stage = "mullvad-up" }, tunnelToken: token);
        using var ok = await h.SendAsync(HttpMethod.Post, "/vpn/stage", TvConnection,
            body: new { stage = "failed", failedAt = "handshake-initiated", reason = "no handshake reply" }, tunnelToken: token);
        using var seen = await h.GetVpnAsync(WindowsConnection);
        using var disable = await h.SendAsync(HttpMethod.Post, "/vpn/disable", TvConnection, body: new { takeover = false }, tunnelToken: token);
        await h.EnableAsync(TvConnection);
        using var afterNewClaim = await h.GetVpnAsync(WindowsConnection);

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var stage = seen.RootElement.GetProperty("exitStage");
        Assert.Equal("failed", stage.GetProperty("stage").GetString());
        Assert.Equal("handshake-initiated", stage.GetProperty("failedAt").GetString());
        Assert.Equal("no handshake reply", stage.GetProperty("reason").GetString());
        Assert.False(seen.RootElement.TryGetProperty("tunnelToken", out var leaked) && leaked.ValueKind == JsonValueKind.String);
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal(JsonValueKind.Null, afterNewClaim.RootElement.GetProperty("exitStage").ValueKind);
    }

    private static HttpClient ProbeLikeClient(string proxyUrl) =>
        new(new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUrl) { BypassProxyOnLocal = false },
            AllowAutoRedirect = false
        })
        { Timeout = TimeSpan.FromSeconds(15) };

    private static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>The in-process LocalService plus its fake internet.</summary>
    private sealed class VpnHarness : IAsyncDisposable
    {
        public const string ExitIp = "198.51.100.10";
        public const string HostIp = "203.0.113.10";

        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpClient _client;
        private readonly Timer _watchdog;

        private VpnHarness(WebApplicationFactory<Program> factory, IpEcho exitEcho, IpEcho hostEcho, HarnessTrace trace)
        {
            _factory = factory;
            ExitEcho = exitEcho;
            HostEcho = hostEcho;
            Trace = trace;
            _client = factory.CreateClient();
            _client.Timeout = TimeSpan.FromSeconds(30);
            // A test that is still running after 40s writes what it was doing (steps + host log).
            _watchdog = new Timer(_ => Trace.Save("hung-40s"), null, TimeSpan.FromSeconds(40), Timeout.InfiniteTimeSpan);
        }

        public HarnessTrace Trace { get; }

        public IpEcho ExitEcho { get; }

        public IpEcho HostEcho { get; }

        public IServiceProvider Services => _factory.Services;

        public HttpClient Client => _client;

        public string ProfilePath => Services.GetRequiredService<VpnProfileStore>().FilePath;

        /// <summary>Enables the profile for the TV connection and brings its exit up.</summary>
        public async Task<FakeCarrier> StartReadyExitAsync()
        {
            var token = await EnableAsync(TvConnection);
            var carrier = await AttachCarrierAsync(TvConnection, token);
            await MarkReadyAsync(TvConnection, token);
            return carrier;
        }

        /// <param name="loopbackCaller">
        /// Requests arrive from 127.0.0.1, as the compute-share host agent's calls do (the pop-proxy header
        /// is only accepted from loopback).
        /// </param>
        public static async Task<VpnHarness> StartAsync(bool loopbackCaller = false, [CallerMemberName] string test = "")
        {
            var trace = new HarnessTrace(test);
            // What the internet sees from the exit (France, another network) and from this host (UK, BT).
            var exitEcho = new IpEcho(ExitIp, "FR", "AS60068");
            var hostEcho = new IpEcho(HostIp, "GB", "AS2856");
            var probe = new EchoProbe(hostEcho);
            var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<ILoggerProvider>(new TraceLoggerProvider(trace));
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(probe);
                    if (loopbackCaller)
                    {
                        services.AddSingleton<IStartupFilter>(new LoopbackCallerStartupFilter());
                    }
                });
            });
            trace.Step("host starting");
            var harness = await Task.Run(() => new VpnHarness(factory, exitEcho, hostEcho, trace)).WaitAsync(TimeSpan.FromSeconds(30));
            trace.Step("host started");
            return harness;
        }

        public async Task<string> EnableAsync(string connection, bool ownerKeepsKey = false)
        {
            using (var put = await SendAsync(HttpMethod.Put, "/vpn/profile?takeover=true", connection, body: new { conf = SampleConf() }))
            {
                Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            }

            using var enable = await SendAsync(HttpMethod.Post, "/vpn/enable", connection,
                body: new { listenHost = ListenHost, listenPort = 48732, takeover = true, ownerKeepsKey });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            using var doc = JsonDocument.Parse(await enable.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("tunnelToken").GetString()!;
        }

        public async Task MarkReadyAsync(string connection, string token)
        {
            using var ready = await SendAsync(HttpMethod.Post, "/vpn/ready", connection, body: new { ready = true }, tunnelToken: token);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        }

        public async Task<JsonDocument> GetVpnAsync(string connection)
        {
            using var response = await SendAsync(HttpMethod.Get, "/vpn", connection);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        }

        public async Task<HttpResponseMessage> SendAsync(
            HttpMethod method,
            string path,
            string connection,
            object? body = null,
            string? tunnelToken = null,
            bool vpnOff = false)
        {
            using var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
            if (tunnelToken is not null)
                request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, tunnelToken);
            if (vpnOff)
                request.Headers.TryAddWithoutValidation(VpnPlaybackGate.ClientVpnHeader, "0");
            if (body is not null)
                request.Content = JsonContent.Create(body);
            Trace.Step($"-> {method} {path} as {connection}");
            var response = await _client.SendAsync(request);
            Trace.Step($"<- {(int)response.StatusCode} {method} {path}");
            return response;
        }

        public async Task<FakeCarrier> AttachCarrierAsync(string connection, string token, bool leakToHost = false, string? refuseHost = null, object? refuseReason = null)
        {
            var ws = _factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = connection;
                request.Headers[VpnSession.TunnelTokenHeader] = token;
            };
            var uri = new UriBuilder(_factory.Server.BaseAddress) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Trace.Step($"carrier connecting as {connection}");
            var socket = await ws.ConnectAsync(uri, connect.Token);
            Trace.Step($"carrier connected as {connection}");
            return new FakeCarrier(socket, leakToHost ? HostEcho.Port : ExitEcho.Port, refuseHost, Trace, refuseReason);
        }

        public async ValueTask DisposeAsync()
        {
            await _watchdog.DisposeAsync();
            Trace.Step("test body done; host stopping");
            _client.Dispose();
            try
            {
                await _factory.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
                Trace.Step("host stopped");
            }
            catch (TimeoutException)
            {
                // Host shutdown waiting on an aborted tunnel request; the test's verdict is already in.
                Trace.Step("host stop timed out (10s)");
                Trace.Save("slow-stop");
            }
            ExitEcho.Dispose();
            HostEcho.Dispose();
        }

        private static string SampleConf()
        {
            var privateKey = Convert.ToBase64String(new byte[32]);
            var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
            return $"""
                [Interface]
                # Device: Placeholder Device
                PrivateKey = {privateKey}
                Address = 10.64.0.2/32
                DNS = 100.64.0.0

                [Peer]
                PublicKey = {publicKey}
                AllowedIPs = 0.0.0.0/0,::0/0
                Endpoint = 192.0.2.10:51820
                """;
        }
    }

    /// <summary>
    /// The exit device's carrier: answers LocalService's opens by dialing "the internet as
    /// seen from the exit" (or, to simulate a leak, from the host), and relays bytes.
    /// </summary>
    private sealed class FakeCarrier : IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly int _internetPort;
        private readonly string? _refuseHost;
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly ConcurrentDictionary<int, NetworkStream> _links = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        private readonly HarnessTrace _trace;

        private readonly object? _refuseReason;

        public FakeCarrier(WebSocket socket, int internetPort, string? refuseHost, HarnessTrace trace, object? refuseReason = null)
        {
            _refuseReason = refuseReason;
            _trace = trace;
            _socket = socket;
            _internetPort = internetPort;
            _refuseHost = refuseHost;
            _loop = Task.Run(LoopAsync);
        }

        public ConcurrentBag<(string Host, int Port)> Opens { get; } = new();

        private async Task LoopAsync()
        {
            var buffer = new byte[RelayFrames.MaxPayload + 64];
            try
            {
                while (_socket.State == WebSocketState.Open && !_stop.IsCancellationRequested)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _socket.ReceiveAsync(buffer, _stop.Token);
                        if (result.MessageType == WebSocketMessageType.Close)
                            return;
                        message.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    var bytes = message.ToArray();
                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var frame = RelayFrames.Parse(Encoding.UTF8.GetString(bytes));
                        var kind = RelayFrames.Kind(frame);
                        var id = int.Parse(RelayFrames.Id(frame));
                        if (kind == "open")
                            _ = OpenAsync(id, frame.GetProperty("host").GetString()!, frame.GetProperty("port").GetInt32());
                        else if (kind == "close" && _links.TryRemove(id, out var closed))
                            closed.Dispose();
                    }
                    else if (RelayFrames.TryDecodeData(bytes, out var streamId, out var payload)
                             && _links.TryGetValue(streamId, out var link))
                    {
                        await link.WriteAsync(payload, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
            {
                _trace.Step("carrier loop ended: " + ex.GetType().Name);
                return;
            }

            _trace.Step("carrier loop ended: " + _socket.State);
        }

        private async Task OpenAsync(int id, string host, int port)
        {
            Opens.Add((host, port));
            _trace.Step($"carrier open #{id} {host}:{port}");
            if (string.Equals(host, _refuseHost, StringComparison.OrdinalIgnoreCase))
            {
                // With no reason this is what an older exit sends.
                await SendTextAsync(_refuseReason is null
                    ? new { t = "open-failed", id }
                    : (object)new { t = "open-failed", id, reason = _refuseReason });
                return;
            }

            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, _internetPort);
            var stream = tcp.GetStream();
            _links[id] = stream;
            await SendTextAsync(new { t = "opened", id });
            _trace.Step($"carrier opened #{id}");
            var buffer = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, _stop.Token)) > 0)
                {
                    await SendBinaryAsync(RelayFrames.EncodeData(id, buffer.AsSpan(0, read)));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or WebSocketException)
            {
            }
            finally
            {
                _links.TryRemove(id, out _);
                try
                {
                    await SendTextAsync(new { t = "close", id });
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
                {
                }

                tcp.Dispose();
            }
        }

        private async Task SendTextAsync(object payload)
        {
            await _send.WaitAsync();
            try
            {
                await _socket.SendAsync(Encoding.UTF8.GetBytes(RelayFrames.Text(payload)), WebSocketMessageType.Text, true, _stop.Token);
            }
            finally
            {
                _send.Release();
            }
        }

        private async Task SendBinaryAsync(byte[] frame)
        {
            await _send.WaitAsync();
            try
            {
                await _socket.SendAsync(frame, WebSocketMessageType.Binary, true, _stop.Token);
            }
            finally
            {
                _send.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            _trace.Step("carrier disposing: " + _socket.State);
            _stop.Cancel();
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", close.Token).WaitAsync(TimeSpan.FromSeconds(2));
                }
                _trace.Step("carrier closed");
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException or TimeoutException)
            {
                _trace.Step("carrier close: " + ex.GetType().Name);
            }

            // Never let teardown hang a test: abort the socket and give the loop a moment.
            _socket.Abort();
            _trace.Step("carrier aborted");
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or TimeoutException)
            {
            }

            foreach (var link in _links.Values)
                link.Dispose();
            _socket.Dispose();
            _trace.Step("carrier disposed");
        }
    }

    /// <summary>
    /// Timestamped steps of one test plus the in-process host's log, written to
    /// %TEMP%/vardy-vpn-liaison-trace when a test runs past 40s or the host is slow to stop,
    /// so a hang names the step it hung on.
    /// </summary>
    internal sealed class HarnessTrace(string test)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly ConcurrentQueue<string> _lines = new();

        public void Step(string text) => _lines.Enqueue($"{_clock.ElapsedMilliseconds,6} ms [{Environment.CurrentManagedThreadId,3}] {text}");

        public string Text => string.Join(Environment.NewLine, _lines);

        public void Save(string why)
        {
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "vardy-vpn-liaison-trace");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, $"{DateTime.Now:HHmmss}-{why}-{test}.txt"), Text);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class LoopbackCallerStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                    await nextMiddleware();
                });
                next(app);
            };
    }

    private sealed class TraceLoggerProvider(HarnessTrace trace) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new TraceLogger(trace, categoryName);

        public void Dispose()
        {
        }

        private sealed class TraceLogger(HarnessTrace trace, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) =>
                logLevel >= (category.StartsWith("VardyParty", StringComparison.Ordinal) ? LogLevel.Debug : LogLevel.Information);

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    trace.Step($"log {logLevel} {category}: {formatter(state, exception)}{(exception is null ? "" : " | " + exception.GetType().Name + ": " + exception.Message)}");
                }
            }
        }
    }

    /// <summary>A tiny HTTP server answering every request with one IP-echo JSON body.</summary>
    private sealed class IpEcho : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly string _body;
        private int _requests;

        public IpEcho(string ip, string country, string asn)
        {
            _body = JsonSerializer.Serialize(new { ip, country_iso = country, country, asn, asn_org = asn == "AS2856" ? "British Telecommunications" : "Datacamp" });
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptAsync);
        }

        public int Port { get; }

        public int Requests => Volatile.Read(ref _requests);

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var header = new StringBuilder();
                            var one = new byte[1];
                            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                            {
                                if (await stream.ReadAsync(one, _stop.Token) == 0)
                                    return;
                                header.Append((char)one[0]);
                            }

                            Interlocked.Increment(ref _requests);
                            var body = Encoding.UTF8.GetBytes(_body);
                            var head = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(head, _stop.Token);
                            await stream.WriteAsync(body, _stop.Token);
                            await stream.FlushAsync(_stop.Token);
                        }
                        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                        {
                        }
                    }
                });
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }

    /// <summary>
    /// IP echo probe: through the proxy it asks "ip-echo.example" (the carrier decides which
    /// side of the internet answers); with no proxy it asks the host-side echo directly.
    /// </summary>
    private sealed class EchoProbe(IpEcho hostEcho) : IVpnSelfTestProbe
    {
        public const string EchoHost = "ip-echo.example";

        public async Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            try
            {
                using var http = proxyUrl is null
                    ? new HttpClient(new SocketsHttpHandler { UseProxy = false })
                    : ProbeLikeClient(proxyUrl.ToString());
                var url = proxyUrl is null
                    ? $"http://127.0.0.1:{hostEcho.Port}/json"
                    : $"http://{EchoHost}:{hostEcho.Port}/json";
                var text = await http.GetStringAsync(url, cancellationToken);
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                return new VpnSelfTestProbeResult(
                    true,
                    proxyUrl is not null,
                    root.GetProperty("ip").GetString(),
                    null,
                    null,
                    root.GetProperty("country").GetString(),
                    null,
                    Asn: root.GetProperty("asn").GetString(),
                    AsnOrg: root.GetProperty("asn_org").GetString());
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                return new VpnSelfTestProbeResult(false, proxyUrl is not null, null, null, null, null, ex.Message);
            }
        }
    }
}
