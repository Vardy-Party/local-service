using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 43: the hybrid egress rule (an exit with no known ASN is accepted when its IP differs from the host's real IP) compared the
/// exit with ONE address of the host, the family the first direct echo happened to answer in. On a dual-stack host an exit sitting on
/// the host's real address in the other family was accepted. The guard now also reads the host's address in the other family
/// (<see cref="IVpnSelfTestProbe.ProbeDirectAsync"/>) and refuses an exit on either. A host with nothing in the other family adds nothing
/// to compare, so the First Possum case (IPv6 exit, no ASN, IPv4-only host) is still accepted.
/// </summary>
public sealed class VpnEgressDualStackTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private const string HostV4Ip = "198.51.100.7";
    private const string HostV6Ip = "2001:db8:aaaa::7";

    private static VpnSelfTestProbeResult Host(string ip) =>
        new(true, false, ip, null, null, "Hostland", null, Asn: "AS64500", AsnOrg: "Host Net", CountryIso: "HL", AsnSource: "echo");

    private static VpnSelfTestProbeResult ExitWithoutAsn(string ip) =>
        new(true, true, ip, null, null, "Exitland", null, CountryIso: "XL", AsnSource: "none");

    private static VpnSelfTestProbeResult NoRoute(string why = "no route in that family") =>
        new(false, false, null, null, null, null, why);

    // Unit
    [Theory]
    [InlineData(HostV4Ip, HostV6Ip, HostV6Ip)] // host answered on IPv4 first; the exit sits on its IPv6 address
    [InlineData(HostV6Ip, HostV4Ip, HostV4Ip)] // host answered on IPv6 first; the exit sits on its IPv4 address
    [InlineData(HostV4Ip, "2001:DB8:AAAA:0:0:0:0:7", HostV6Ip)] // the same IPv6 address spelled differently
    [InlineData(HostV6Ip, HostV4Ip, "::ffff:198.51.100.7")] // IPv4-mapped spelling of the other-family address
    public void Judge_WhenTheExitIsOnTheHostsRealAddressInTheOtherFamily_IsRefused(string primary, string otherFamily, string exitIp)
    {
        // Arrange
        var exit = ExitWithoutAsn(exitIp);

        // Act
        var check = VpnEgressGuard.Judge(exit, null, Host(primary), "TV", Now, directOtherFamily: Host(otherFamily));

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("direct IP", check.Error, StringComparison.Ordinal);
        Assert.Equal(VpnEgressGuard.SameAddressReason, check.Reason);
        Assert.Equal(primary, check.DirectIp);
    }

    [Theory]
    [InlineData(HostV4Ip, HostV6Ip, "2001:db8:ffff::1")]
    [InlineData(HostV6Ip, HostV4Ip, "203.0.113.50")]
    public void Judge_WhenTheExitDiffersFromBothOfTheHostsAddresses_IsVerified(string primary, string otherFamily, string exitIp)
    {
        // Arrange
        var exit = ExitWithoutAsn(exitIp);

        // Act
        var check = VpnEgressGuard.Judge(exit, null, Host(primary), "TV", Now, directOtherFamily: Host(otherFamily));

        // Assert
        Assert.True(check.Verified);
    }

    [Fact]
    public void Judge_WhenTheHostHasNoAddressInTheOtherFamily_AnExitInThatFamilyIsStillVerified()
    {
        // Arrange — the First Possum shape: an IPv6 exit with no ASN, an IPv4-only host
        var exit = ExitWithoutAsn("2001:db8:ffff::1");

        // Act
        var withoutOther = VpnEgressGuard.Judge(exit, null, Host(HostV4Ip), "TV", Now, directOtherFamily: null);
        var withFailedOther = VpnEgressGuard.Judge(exit, null, Host(HostV4Ip), "TV", Now, directOtherFamily: NoRoute());

        // Assert
        Assert.True(withoutOther.Verified);
        Assert.True(withFailedOther.Verified);
    }

    [Fact]
    public void Judge_WhenTheProviderReportsTheHostsOtherFamilyAddress_IsRefused()
    {
        // Arrange
        var generic = ExitWithoutAsn("2001:db8:ffff::1");
        var provider = new VpnSelfTestProbeResult(true, true, HostV6Ip, null, null, "Exitland", null, ExitHostname: "xl-wg-001");

        // Act
        var check = VpnEgressGuard.Judge(generic, provider, Host(HostV4Ip), "TV", Now, directOtherFamily: Host(HostV6Ip));

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("direct IP", check.Error, StringComparison.Ordinal);
    }

    // Business rule: the guard's own reads and caching, with a probe that answers per family
    private sealed class FamilyProbe(VpnSelfTestProbeResult primary, VpnSelfTestProbeResult exit, VpnSelfTestProbeResult? v4 = null, VpnSelfTestProbeResult? v6 = null) : IVpnSelfTestProbe
    {
        public List<AddressFamily> FamilyAsks { get; } = [];
        public int DirectReads { get; private set; }

        /// <summary>What the direct (no proxy) read answers; settable so a test can make a later baseline re-read fail.</summary>
        public VpnSelfTestProbeResult Primary { get; set; } = primary;

        /// <summary>What the IPv6 family read answers; settable so a test can change the host's other-family address.</summary>
        public VpnSelfTestProbeResult? V6 { get; set; } = v6;

        /// <summary>When set, the next family read throws it (once).</summary>
        public Exception? FailNextFamilyAsk { get; set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                DirectReads++;
            }

            return Task.FromResult(proxyUrl is null ? Primary : exit);
        }

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(AddressFamily family, CancellationToken cancellationToken)
        {
            FamilyAsks.Add(family);
            if (FailNextFamilyAsk is { } failure)
            {
                FailNextFamilyAsk = null;
                throw failure;
            }

            return Task.FromResult((family == AddressFamily.InterNetwork ? v4 : V6) ?? NoRoute());
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static VpnEgressGuard GuardFor(FamilyProbe probe, ManualClock? clock = null) =>
        new(probe, NullLogger<VpnEgressGuard>.Instance, clock ?? new ManualClock(Now));

    [Fact]
    public async Task VerifyAsync_ForADualStackHostWhoseExitIsItsRealIPv6Address_IsRefused()
    {
        // Arrange
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip), v6: Host(HostV6Ip));
        var guard = GuardFor(probe);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains(HostV6Ip, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EvaluateAsync_GivesTheSameVerdictAsVerifyAsync_ForTheSelfTest()
    {
        // Arrange
        var probe = new FamilyProbe(Host(HostV6Ip), ExitWithoutAsn(HostV4Ip), v4: Host(HostV4Ip));
        var guard = GuardFor(probe);

        // Act
        var evaluated = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var verified = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(evaluated.Verified);
        Assert.Equal(verified.Verified, evaluated.Verified);
        Assert.Equal(verified.Error, evaluated.Error);
    }

    [Fact]
    public async Task VerifyAsync_ForAnIPv4OnlyHostAndAnIPv6ExitWithNoAsn_IsStillVerified()
    {
        // Arrange — the host has no IPv6 route: the family read fails
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn("2001:db8:ffff::1"));
        var guard = GuardFor(probe);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
    }

    [Theory]
    [InlineData(HostV4Ip, AddressFamily.InterNetworkV6)]
    [InlineData(HostV6Ip, AddressFamily.InterNetwork)]
    [InlineData("::ffff:198.51.100.7", AddressFamily.InterNetworkV6)] // an IPv4-mapped answer is an IPv4 host
    public async Task VerifyAsync_AsksForTheFamilyTheFirstEchoDidNotAnswerIn(string primaryIp, AddressFamily expected)
    {
        // Arrange
        var probe = new FamilyProbe(Host(primaryIp), ExitWithoutAsn("203.0.113.50"));
        var guard = GuardFor(probe);

        // Act
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal([expected], probe.FamilyAsks);
    }

    [Fact]
    public async Task TheOtherFamilyIsReadWithTheBaseline_NotOnEveryCheck_AndReReadWhenTheBaselineExpires()
    {
        // Arrange
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn("2001:db8:ffff::1"), v6: Host(HostV6Ip));
        var clock = new ManualClock(Now);
        var guard = GuardFor(probe, clock);

        // Act
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        await guard.VerifyAsync("conn-2", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var readsWhileFresh = (probe.DirectReads, probe.FamilyAsks.Count);
        clock.Now = Now + VpnEgressGuard.DirectTtl + TimeSpan.FromSeconds(1);
        await guard.VerifyAsync("conn-3", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal((1, 1), readsWhileFresh);
        Assert.Equal(2, probe.DirectReads);
        Assert.Equal(2, probe.FamilyAsks.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOtherFamilyReadThatIsCancelledOrThrows_LeavesNoFreshBaselineBehind_SoTheNextCheckStillRefusesTheHostsOtherAddress(bool cancelled)
    {
        // Arrange — the first check's other-family read fails; the host really is on the exit's IPv6 address
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip), v6: Host(HostV6Ip))
        {
            FailNextFamilyAsk = cancelled ? new OperationCanceledException() : new InvalidOperationException("echo host blew up")
        };
        var guard = GuardFor(probe);

        // Act
        var firstFailed = await Record.ExceptionAsync(() => guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None));
        var second = await guard.VerifyAsync("conn-2", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.NotNull(firstFailed);
        Assert.False(second.Verified);
        Assert.Contains(HostV6Ip, second.Error, StringComparison.Ordinal);
        Assert.Equal(2, probe.DirectReads);
    }

    [Fact]
    public async Task WhenTheBaselineCannotBeReReadAndTheStaleOneIsReused_ItStillCarriesTheCachedOtherFamilyAddress()
    {
        // Arrange
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip), v6: Host(HostV6Ip));
        var clock = new ManualClock(Now);
        var guard = GuardFor(probe, clock);
        await guard.VerifyAsync("conn-0", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.Primary = NoRoute("host echo is down");
        clock.Now = Now + VpnEgressGuard.DirectTtl + TimeSpan.FromMinutes(1);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.True(check.DirectStale);
        Assert.Contains(HostV6Ip, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOtherFamilyReadThatFoundNothing_IsReadAgainAfterTheShortRetryTtl_NotOnEveryCheck_AndNotOnlyWhenTheBaselineExpires()
    {
        // Arrange — the first read of the host's IPv6 address fails (a one-off); later the host answers it, and the exit sits on it
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip));
        var clock = new ManualClock(Now);
        var guard = GuardFor(probe, clock);

        // Act
        var first = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl - TimeSpan.FromSeconds(1);
        await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var asksBeforeRetryTtl = probe.FamilyAsks.Count;
        probe.V6 = Host(HostV6Ip);
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl + TimeSpan.FromSeconds(1);
        var afterRetryTtl = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(first.Verified); // nothing known yet: the documented fail-open for this window
        Assert.Equal(1, asksBeforeRetryTtl);
        Assert.Equal(2, probe.FamilyAsks.Count);
        Assert.Equal(1, probe.DirectReads);
        Assert.False(afterRetryTtl.Verified);
    }

    [Fact]
    public void TheForcedFamilyProbe_HasShorterTimeoutsThanAProxiedProbe()
    {
        // Arrange
        var proxiedProbeTimeout = TimeSpan.FromSeconds(20);

        // Act
        var connect = HttpVpnSelfTestProbe.FamilyProbeConnectTimeout;
        var total = HttpVpnSelfTestProbe.FamilyProbeTimeout;

        // Assert
        Assert.True(connect > TimeSpan.Zero && connect < total && total < proxiedProbeTimeout);
    }

    [Fact]
    public async Task AProbeThatCannotForceAFamily_LeavesTheRuleAsItWas()
    {
        // Arrange — the interface default answers "not supported"
        var guard = new VpnEgressGuard(new PlainProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip)), NullLogger<VpnEgressGuard>.Instance, new ManualClock(Now));

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
    }

    private sealed class PlainProbe(VpnSelfTestProbeResult primary, VpnSelfTestProbeResult exit) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null ? primary : exit);
    }

    // E2E 1: the real HTTP probe, forced to one family, against a local echo server that listens on IPv4 loopback only
    private static async Task<(WebApplication App, string Base)> StartEchoAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/echo", () => Results.Content("""{"ip":"198.51.100.7","country":"Hostland","country_iso":"HL"}""", "application/json"));
        await app.StartAsync();
        return (app, app.Urls.First().TrimEnd('/'));
    }

    private static HttpVpnSelfTestProbe ProbeFor(string echoUrl) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = echoUrl }).Build());

    [Fact]
    public async Task HttpProbe_ForcedToIPv4_ReachesAnIPv4EchoAndForcedToIPv6_DoesNot()
    {
        // Arrange — "localhost" resolves in both families; only 127.0.0.1 has a listener
        var (app, baseUrl) = await StartEchoAsync();
        await using var _ = app;
        var probe = ProbeFor(baseUrl.Replace("127.0.0.1", "localhost", StringComparison.Ordinal) + "/echo");

        // Act
        var v4 = await probe.ProbeDirectAsync(AddressFamily.InterNetwork, CancellationToken.None);
        var v6 = await probe.ProbeDirectAsync(AddressFamily.InterNetworkV6, CancellationToken.None);

        // Assert
        Assert.True(v4.Ok);
        Assert.Equal(HostV4Ip, v4.Ip);
        Assert.False(v6.Ok);
        Assert.Null(v6.Ip);
        Assert.DoesNotContain("VPN proxy", v6.Error, StringComparison.Ordinal);
        Assert.Contains("IPv6", v6.Error, StringComparison.Ordinal);
    }

    // E2E 2: the real host, real /vpn/self-test, a dual-stack host
    private static string SampleConf() => $"""
        [Interface]
        # Device: Blue Heron
        PrivateKey = {Convert.ToBase64String(new byte[32])}
        Address = 10.64.0.2/32
        DNS = 100.64.0.0

        [Peer]
        PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
        AllowedIPs = 0.0.0.0/0,::0/0
        Endpoint = 192.0.2.10:51820
        """;

    private static async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, WebSocket Socket)> StartRealHostAsync(string connection, IVpnSelfTestProbe probe)
    {
        var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IVpnSelfTestProbe>();
            services.AddSingleton(probe);
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            // Only a capturing provider: the Windows event log provider is disposed with the host and throws on a late line.
            services.RemoveAll<ILoggerProvider>();
            services.AddSingleton<ILoggerProvider>(new ListLoggerProvider());
        }));
        var client = factory.CreateClient();
        using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf() });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = "192.168.55.20", listenPort = 48732 });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString()!;

        var ws = factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = request =>
        {
            request.Headers["X-Vardy-Connection"] = connection;
            request.Headers[VpnSession.TunnelTokenHeader] = token;
        };
        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = await ws.ConnectAsync(new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri, connectCts.Token);

        using var ready = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
        ready.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        ready.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
        ready.Content = JsonContent.Create(new { ready = true });
        using var readyResponse = await client.SendAsync(ready);
        Assert.Equal(HttpStatusCode.OK, readyResponse.StatusCode);
        return (factory, client, socket);
    }

    private static async Task<(HttpStatusCode Status, bool EgressOk, string? Detail)> SelfTestAsync(HttpClient client, string connection)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "1");
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var hop = body.RootElement.GetProperty("hops").EnumerateArray().Single(h => h.GetProperty("id").GetString() == VpnSelfTest.HopEgressProbe);
        return (response.StatusCode, hop.GetProperty("ok").GetBoolean(), hop.TryGetProperty("detail", out var d) ? d.GetString() : null);
    }

    [Fact]
    public async Task RealSelfTest_ForADualStackHostWhoseExitIsItsRealIPv6Address_FailsTheEgressHop()
    {
        // Arrange
        var connection = "viewer-dual-" + Guid.NewGuid().ToString("N");
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn(HostV6Ip), v6: Host(HostV6Ip));
        var (factory, client, socket) = await StartRealHostAsync(connection, probe);
        await using var _ = factory;
        using var __ = socket;

        // Act
        var (status, egressOk, detail) = await SelfTestAsync(client, connection);

        // Assert
        Assert.False(egressOk);
        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.Contains(HostV6Ip, detail, StringComparison.Ordinal);
        Assert.StartsWith(VpnEgressGuard.SameAddressReason + ": ", detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealSelfTest_ForAnIPv4OnlyHostAndAnIPv6ExitWithNoAsn_PassesTheEgressHop()
    {
        // Arrange — First Possum
        var connection = "viewer-possum-" + Guid.NewGuid().ToString("N");
        var probe = new FamilyProbe(Host(HostV4Ip), ExitWithoutAsn("2001:db8:ffff::1"));
        var (factory, client, socket) = await StartRealHostAsync(connection, probe);
        await using var _ = factory;
        using var __ = socket;

        // Act
        var (status, egressOk, _) = await SelfTestAsync(client, connection);

        // Assert
        Assert.True(egressOk);
        Assert.Equal(HttpStatusCode.OK, status);
    }
}
