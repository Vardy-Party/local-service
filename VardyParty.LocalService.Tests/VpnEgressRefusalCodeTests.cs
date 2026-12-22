using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 50: three egress refusals (the exit is this host's own address, it is in this host's own country and network, the provider says
/// it is not one of its exits) carried only free text, so the Client had to match wording. Each now carries a stable <c>reason</c> code in
/// the /play and /v2 503 body, in the guard's verdict and on the self-test's egress hop. The existing texts are NOT changed (Client PR 269
/// still matches them); the hop detail only gains the <c>code: </c> prefix the five older codes already have.
/// </summary>
public sealed class VpnEgressRefusalCodeTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private static readonly VpnSelfTestProbeResult HostDirect =
        new(true, false, "198.51.100.7", null, null, "Hostland", null, Asn: "AS64500", AsnOrg: "Host Net", CountryIso: "HL", AsnSource: "echo");

    /// <summary>One refusal, written once and used by every tier: what the probes answer, the mode, the code and the unchanged text.</summary>
    private sealed record Scenario(
        string Name,
        string Code,
        string UnchangedText,
        VpnSelfTestProbeResult Generic,
        VpnSelfTestProbeResult? Provider,
        VpnEgressProbeMode Mode)
    {
        public override string ToString() => Name;
    }

    private static readonly Scenario SameAddress = new(
        "same-address",
        "egress-same-address",
        "equals this host's direct IP 198.51.100.7",
        new(true, true, "198.51.100.7", null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL", AsnSource: "echo"),
        null,
        VpnEgressProbeMode.Generic);

    private static readonly Scenario SameNetwork = new(
        "same-network",
        "egress-same-network",
        "is in this host's own country and network (Hostland, AS64500)",
        new(true, true, "198.51.100.99", null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL", AsnSource: "echo"),
        null,
        VpnEgressProbeMode.Generic);

    private static readonly Scenario NotProviderExit = new(
        "not-a-provider-exit",
        "egress-not-a-provider-exit",
        "is not leaving through the VPN exit",
        new(true, true, "203.0.113.9", null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL", AsnSource: "echo"),
        new(false, true, "203.0.113.9", null, null, "Exitland", "egress IP 203.0.113.9 is not leaving through the VPN exit"),
        VpnEgressProbeMode.ProviderExitAssert);

    public static TheoryData<string> Names => new() { SameAddress.Name, SameNetwork.Name, NotProviderExit.Name };

    private static Scenario ByName(string name) => new[] { SameAddress, SameNetwork, NotProviderExit }.Single(s => s.Name == name);

    private sealed class ScenarioProbe(Scenario scenario) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null
                ? HostDirect
                : mode == VpnEgressProbeMode.ProviderExitAssert ? scenario.Provider! : scenario.Generic);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static VpnEgressGuard GuardFor(Scenario scenario) =>
        new(new ScenarioProbe(scenario), NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

    // Unit
    [Fact]
    public void TheCodesAreTheStableStringsTheClientWillMatch()
    {
        // Arrange — the wire values are a contract with the Client (Client PR 269); changing one is a breaking change
        var expected = new[] { "egress-same-address", "egress-same-network", "egress-not-a-provider-exit" };

        // Act
        var actual = new[] { VpnEgressGuard.SameAddressReason, VpnEgressGuard.SameNetworkReason, VpnEgressGuard.NotProviderExitReason };

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Judge_EachOfTheThreeRefusals_CarriesItsOwnCode_AndKeepsItsText(string name)
    {
        // Arrange
        var scenario = ByName(name);

        // Act
        var check = VpnEgressGuard.Judge(scenario.Generic, scenario.Provider, HostDirect, "TV", Now, providerRequired: scenario.Mode == VpnEgressProbeMode.ProviderExitAssert);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(scenario.Code, check.Reason);
        Assert.Contains(scenario.UnchangedText, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_AProviderTextThatLooksLikeAnotherCode_DoesNotChangeTheCode()
    {
        // Arrange
        var provider = new VpnSelfTestProbeResult(false, true, "203.0.113.9", null, null, null, "egress-unverified: spoofed by provider text");

        // Act
        var check = VpnEgressGuard.Judge(NotProviderExit.Generic, provider, HostDirect, "TV", Now, providerRequired: true);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.NotProviderExitReason, check.Reason);
    }

    [Fact]
    public void Judge_AVerifiedExit_HasNoReason()
    {
        // Arrange
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.50", null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL", AsnSource: "echo");

        // Act
        var check = VpnEgressGuard.Judge(exit, null, HostDirect, "TV", Now);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Reason);
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void EgressHopDetail_PrefixesTheCodeOnTheThreeRefusals_AndKeepsTheOldTextInside(string name)
    {
        // Arrange
        var scenario = ByName(name);
        var check = VpnEgressGuard.Judge(scenario.Generic, scenario.Provider, HostDirect, "TV", Now, providerRequired: scenario.Mode == VpnEgressProbeMode.ProviderExitAssert);

        // Act
        var detail = VpnSelfTest.EgressHopDetail(check);

        // Assert
        Assert.StartsWith(scenario.Code + ": ", detail, StringComparison.Ordinal);
        Assert.EndsWith(check.Error!, detail, StringComparison.Ordinal);
    }

    [Fact]
    public void EgressHopDetail_LeavesAnAlreadyCodedRefusalAndAnUncodedOneUnchanged()
    {
        // Arrange
        var coded = VpnEgressGuard.Judge(new(false, true, null, null, null, null, "rate limited"), null, HostDirect, "TV", Now);
        var uncoded = new VpnEgressCheck(false, null, null, null, null, null, null, null, null, null, "some other text", Now);

        // Act
        var codedDetail = VpnSelfTest.EgressHopDetail(coded);
        var uncodedDetail = VpnSelfTest.EgressHopDetail(uncoded);

        // Assert
        Assert.Equal(coded.Error, codedDetail);
        Assert.StartsWith(VpnEgressGuard.UnverifiedReason + ": ", codedDetail, StringComparison.Ordinal);
        Assert.Equal("some other text", uncodedDetail);
    }

    // Business rule: the guard, for both of its entry points
    [Theory]
    [MemberData(nameof(Names))]
    public async Task VerifyAsync_AndEvaluateAsync_BothAnswerTheRefusalWithItsCode(string name)
    {
        // Arrange
        var scenario = ByName(name);
        var guard = GuardFor(scenario);

        // Act
        var verified = await guard.VerifyAsync("conn-1", Proxy, "TV", scenario.Mode, CancellationToken.None);
        var evaluated = await guard.EvaluateAsync(Proxy, "TV", scenario.Mode, CancellationToken.None);

        // Assert
        Assert.False(verified.Verified);
        Assert.False(evaluated.Verified);
        Assert.Equal(scenario.Code, verified.Reason);
        Assert.Equal(scenario.Code, evaluated.Reason);
        Assert.Equal(verified.Error, evaluated.Error);
    }

    // E2E: the real host, real routes and real self-test
    private static string SampleConf(string endpoint) => $"""
        [Interface]
        # Device: Blue Heron
        PrivateKey = {Convert.ToBase64String(new byte[32])}
        Address = 10.64.0.2/32
        DNS = 100.64.0.0

        [Peer]
        PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
        AllowedIPs = 0.0.0.0/0,::0/0
        Endpoint = {endpoint}
        """;

    private static async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, WebSocket Socket)> StartRealHostAsync(string connection, Scenario scenario)
    {
        var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IVpnSelfTestProbe>();
            services.AddSingleton<IVpnSelfTestProbe>(new ScenarioProbe(scenario));
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            // Only a capturing provider: the Windows event log provider is disposed with the host and throws on a late line.
            services.RemoveAll<ILoggerProvider>();
            services.AddSingleton<ILoggerProvider>(new ListLoggerProvider());
        }));
        var client = factory.CreateClient();
        var endpoint = scenario.Mode == VpnEgressProbeMode.ProviderExitAssert ? "gb-lon-wg-001.mullvad.net:51820" : "192.0.2.10:51820";
        using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(endpoint) });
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

    private static HttpRequestMessage VpnRequest(HttpMethod method, string path, string connection, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "1");
        return request;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task RealSelfTest_TheEgressHopCarriesTheCodeAsAFieldAndAsTheDetailPrefix(string name)
    {
        // Arrange
        var scenario = ByName(name);
        var connection = "viewer-code-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket) = await StartRealHostAsync(connection, scenario);
        await using var _ = factory;
        using var __ = socket;
        using var request = VpnRequest(HttpMethod.Post, "/vpn/self-test", connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var hop = body.RootElement.GetProperty("hops").EnumerateArray().Single(h => h.GetProperty("id").GetString() == VpnSelfTest.HopEgressProbe);
        Assert.False(hop.GetProperty("ok").GetBoolean());
        Assert.Equal(scenario.Code, hop.GetProperty("reason").GetString());
        var detail = hop.GetProperty("detail").GetString()!;
        Assert.StartsWith(scenario.Code + ": ", detail, StringComparison.Ordinal);
        Assert.Contains(scenario.UnchangedText, detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealSelfTest_APassingHopStillSerializesReasonAsNull_OnEveryHop()
    {
        // Arrange — an exit on another network and country than the host
        var passing = new Scenario("verified", "", "", new(true, true, "203.0.113.50", null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL", AsnSource: "echo"), null, VpnEgressProbeMode.Generic);
        var connection = "viewer-pass-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket) = await StartRealHostAsync(connection, passing);
        await using var _ = factory;
        using var __ = socket;
        using var request = VpnRequest(HttpMethod.Post, "/vpn/self-test", connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var hops = body.RootElement.GetProperty("hops").EnumerateArray().ToList();
        Assert.NotEmpty(hops);
        Assert.All(hops, h => Assert.Equal(JsonValueKind.Null, h.GetProperty("reason").ValueKind));
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task RealPlay_Answers503WithTheCodeAndTheUnchangedDetailText(string name)
    {
        // Arrange
        var scenario = ByName(name);
        var connection = "viewer-play-code-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket) = await StartRealHostAsync(connection, scenario);
        await using var _ = factory;
        using var __ = socket;
        using var request = VpnRequest(HttpMethod.Get, "/play/https%3A%2F%2Fexample.test%2Fpage", connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("vpn egress not verified", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(scenario.Code, body.RootElement.GetProperty("reason").GetString());
        var detail = body.RootElement.GetProperty("detail").GetString()!;
        Assert.Contains(scenario.UnchangedText, detail, StringComparison.Ordinal);
        Assert.DoesNotContain(scenario.Code, detail, StringComparison.Ordinal);
    }
}
