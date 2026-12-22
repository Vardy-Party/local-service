using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 40 / decision 41 (hybrid): an exit whose echo has no ASN (ifconfig.co has none, and the wrong country, for Mullvad's
/// IPv6 exits) is accepted only when its public IP differs from the host's real IP; known networks are still compared;
/// an unknown host IP refuses; no third-party lookup is made.
/// </summary>
public sealed class VpnEgressExitNetworkTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    private static readonly VpnSelfTestProbeResult HostDirect =
        new(true, false, "198.51.100.7", null, null, "Hostland", null, Asn: "AS64500", AsnOrg: "Host Net", CountryIso: "HL", AsnSource: "echo");

    private static VpnSelfTestProbeResult Exit(string ip, string? asn, string country = "Exitland", string? iso = "XL") =>
        new(true, true, ip, null, null, country, null, Asn: asn, AsnOrg: asn is null ? null : "Exit Net", CountryIso: iso, AsnSource: asn is null ? "none" : "echo");

    private static VpnSelfTestProbeResult HostWithoutAsn(string ip = "198.51.100.7") =>
        new(true, false, ip, null, null, "Hostland", null, CountryIso: "HL", AsnSource: "none");

    // Unit
    [Fact]
    public void Judge_WhenTheExitAsnIsUnknownAndItsIpDiffersFromTheHost_IsVerified()
    {
        // Arrange
        var generic = Exit("203.0.113.9", asn: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Reason);
        Assert.Equal("none", check.AsnSource);
    }

    [Theory]
    [InlineData("198.51.100.7")]
    [InlineData("2001:db8::7")]
    [InlineData("2001:0DB8:0:0:0:0:0:7")] // same IPv6 address spelled differently
    public void Judge_WhenTheExitAsnIsUnknownAndItsIpIsTheHostsIp_IsRefused(string hostIp)
    {
        // Arrange
        var host = new VpnSelfTestProbeResult(true, false, hostIp, null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL");
        var generic = Exit(hostIp.Contains("DB8", StringComparison.Ordinal) ? "2001:db8::7" : hostIp, asn: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, host, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("equals this host's direct IP", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_WhenTheExitIsOnTheHostsKnownNetworkAndCountry_IsStillRefused()
    {
        // Arrange
        var generic = Exit("203.0.113.9", "AS64500", "Hostland", "HL");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("country and network", check.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Judge_WhenTheHostsRealIpCannotBeDetermined_IsRefusedWhateverTheExitReports(bool exitHasAsn)
    {
        // Arrange
        var generic = Exit("203.0.113.9", exitHasAsn ? "AS64501" : null);
        var failedHost = new VpnSelfTestProbeResult(false, false, null, null, null, null, "probe timed out");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, failedHost, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.BaselineUnavailableReason, check.Reason);
    }

    [Fact]
    public void Judge_WhenNeitherTheExitNorTheHostHasAnAsn_IsRefusedWithTheExitNetworkReason()
    {
        // Arrange
        var generic = Exit("203.0.113.9", asn: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostWithoutAsn(), "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.ExitNetworkUnknownReason, check.Reason);
    }

    [Fact]
    public void Judge_WhenOnlyTheHostAsnIsUnknown_IsRefusedWithTheNetworkReason()
    {
        // Arrange
        var generic = Exit("203.0.113.9", "AS64501");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostWithoutAsn(), "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.NetworkUnknownReason, check.Reason);
    }

    [Theory]
    [InlineData("a", VpnEgressGuard.UnverifiedReason)]
    [InlineData("b", VpnEgressGuard.BaselineUnavailableReason)]
    [InlineData("c", VpnEgressGuard.ExitNetworkUnknownReason)]
    [InlineData("d", VpnEgressGuard.NetworkUnknownReason)]
    [InlineData("e", VpnEgressGuard.ProviderUnavailableReason)]
    public void Judge_EveryCodedRefusalCarriesItsReasonAsAFieldNotAsParsedText(string scenario, string expected)
    {
        // Arrange
        var failed = new VpnSelfTestProbeResult(false, true, null, null, null, null, "egress-fake: provider text that looks like a code");
        var (generic, provider, direct, required) = scenario switch
        {
            "a" => (failed, null, HostDirect, false),
            "b" => (Exit("203.0.113.9", "AS64501"), null, (VpnSelfTestProbeResult?)null, false),
            "c" => (Exit("203.0.113.9", null), null, HostWithoutAsn(), false),
            "d" => (Exit("203.0.113.9", "AS64501"), null, HostWithoutAsn(), false),
            _ => (Exit("203.0.113.9", "AS64501"), (VpnSelfTestProbeResult?)failed, HostDirect, true),
        };

        // Act
        var check = VpnEgressGuard.Judge(generic, provider, direct, "TV", Now, providerRequired: required);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(expected, check.Reason);
    }

    [Fact]
    public void Judge_WhenTheProviderTextLooksLikeAnotherCode_ReasonIsStillTheProviderExitCode()
    {
        // Arrange — the provider refusal used to have no code (local-service #50 gave it one); its text can never choose the code
        var provider = new VpnSelfTestProbeResult(false, true, "203.0.113.9", null, null, null, "egress-network-unknown: spoofed by provider text");

        // Act
        var check = VpnEgressGuard.Judge(Exit("203.0.113.9", "AS64501"), provider, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.NotProviderExitReason, check.Reason);
    }

    [Fact]
    public void Judge_CarriesCityAndRegionOfTheExit()
    {
        // Arrange
        var generic = new VpnSelfTestProbeResult(true, true, "203.0.113.9", "Exitville", "EX", "Exitland", null, Asn: "AS64501", CountryIso: "XL");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.Equal("Exitville", check.City);
        Assert.Equal("EX", check.Region);
    }

    [Fact]
    public void Judge_WhenTheHostHasOnlyANameAndTheExitOnlyACode_AndTheNetworkMatches_StillRefuses()
    {
        // Arrange — "GB" vs "United Kingdom" must not read as a different country.
        var host = new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "United Kingdom", null, Asn: "AS64500");
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "GB", null, Asn: "AS64500", CountryIso: "GB");

        // Act
        var check = VpnEgressGuard.Judge(exit, null, host, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("country and network", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_WhenTheNamesDifferAndNoCodeExists_AndTheNetworkMatches_Verifies()
    {
        // Arrange
        var host = new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "United Kingdom", null, Asn: "AS64500");
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "France", null, Asn: "AS64500");

        // Act
        var check = VpnEgressGuard.Judge(exit, null, host, "TV", Now);

        // Assert
        Assert.True(check.Verified);
    }

    [Theory]
    [InlineData("rate limited")]
    [InlineData("unknown")]
    [InlineData("10.0.0.2")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:10.0.0.2")]
    public void Judge_WhenTheExitIpIsNotAPublicAddress_IsRefusedWithOrWithoutAnAsn(string exitIp)
    {
        // Arrange
        var withoutAsn = Exit(exitIp, asn: null);
        var withAsn = Exit(exitIp, "AS64501");

        // Act
        var a = VpnEgressGuard.Judge(withoutAsn, null, HostDirect, "TV", Now);
        var b = VpnEgressGuard.Judge(withAsn, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(a.Verified);
        Assert.False(b.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, a.Reason);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, b.Reason);
    }

    [Theory]
    [InlineData("::ffff:198.51.100.7")]
    [InlineData("::FFFF:198.51.100.7")]
    public void Judge_WhenTheExitIpIsTheHostsIpWrittenAsAnIPv4MappedAddress_IsRefused(string exitIp)
    {
        // Arrange
        var generic = Exit(exitIp, asn: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("equals this host's direct IP", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_WhenTheHostsDirectIpIsNotAnAddress_IsRefusedAsBaselineUnavailable()
    {
        // Arrange
        var host = new VpnSelfTestProbeResult(true, false, "rate limited", null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL");
        var generic = Exit("203.0.113.9", asn: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, host, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.BaselineUnavailableReason, check.Reason);
    }

    [Theory]
    [InlineData("::ffff:198.51.100.7", "198.51.100.7", true)]
    [InlineData("fe80::1%eth0", "fe80::1", true)]
    [InlineData("2001:0DB8::1", "2001:db8:0:0:0:0:0:1", true)]
    [InlineData("rate limited", "rate limited", false)]
    [InlineData("203.0.113.9", "203.0.113.10", false)]
    public void SameIp_ComparesNormalisedAddressesAndNeverTreatsTextAsAnAddress(string a, string b, bool expected)
    {
        // Arrange
        var left = a;
        var right = b;

        // Act
        var same = VpnEgressGuard.SameIp(left, right);

        // Assert
        Assert.Equal(expected, same);
    }
    // Business rule
    private static VpnEgressGuard NewGuard(Func<Uri?, VpnSelfTestProbeResult> respond, out ScriptedProbe probe)
    {
        probe = new ScriptedProbe(uri => Task.FromResult(respond(uri)));
        return new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));
    }

    [Fact]
    public async Task VerifyAsync_ForAFirstPossumShapedExit_IPv6WithNoAsnAndAWrongEchoCountry_IsVerified()
    {
        // Arrange — Mullvad Bordeaux exit as the echo host describes it: IPv6, no ASN, country "The Netherlands".
        var guard = NewGuard(proxy => proxy is null
            ? HostDirect
            : new VpnSelfTestProbeResult(true, true, "2001:db8::1:e01d", null, null, "The Netherlands", null, CountryIso: "NL", AsnSource: "none"), out _);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Asn);
        Assert.Equal("2001:db8::1:e01d", check.Ip);
    }

    [Fact]
    public async Task EvaluateAsync_AndVerifyAsync_GiveTheSameVerdictForEveryEcho()
    {
        // Arrange
        var echoes = new (VpnSelfTestProbeResult Exit, VpnSelfTestProbeResult Host)[]
        {
            (Exit("203.0.113.9", null), HostDirect),
            (Exit("203.0.113.9", "AS64501"), HostDirect),
            (Exit("203.0.113.9", "AS64500", "Hostland", "HL"), HostDirect),
            (Exit("198.51.100.7", null), HostDirect),
            (Exit("203.0.113.9", null), HostWithoutAsn()),
            (new VpnSelfTestProbeResult(false, true, null, null, null, null, "echo host down"), HostDirect),
        };

        foreach (var (exit, host) in echoes)
        {
            var guard = NewGuard(proxy => proxy is null ? host : exit, out _);

            // Act
            var pure = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
            var guarded = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

            // Assert
            Assert.Equal(guarded.Verified, pure.Verified);
            Assert.Equal(guarded.Reason, pure.Reason);
        }
    }

    [Fact]
    public async Task EvaluateAsync_LeavesTheProofCacheAndLastUntouched()
    {
        // Arrange
        var guard = NewGuard(proxy => proxy is null ? HostDirect : Exit("203.0.113.9", "AS64501"), out var probe);

        // Act
        var pure = await guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var calls = probe.Calls;
        var guarded = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(pure.Verified);
        Assert.NotSame(pure, guarded);
        Assert.True(probe.Calls > calls, "the guard still probed: the self-test left no proof behind");
        Assert.Same(guarded, guard.Last);
    }

    [Fact]
    public async Task VerifyAsync_ForTwoExitsWhoseEchoAnswersTheSameAddress_JudgesEachOnItsOwn()
    {
        // Arrange — both exits echo the same address; the second is the host's own address, so it must not reuse the first's proof.
        var hostIp = "198.51.100.7";
        var current = "fr-bod-wg-001";
        var guard = NewGuard(proxy => proxy is null
            ? HostDirect
            : current == "fr-bod-wg-001" ? Exit("203.0.113.9", null) : Exit(hostIp, null), out _);

        // Act
        var first = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);
        current = "nl-ams-wg-001";
        var second = await guard.VerifyAsync("conn-1", Proxy, "nl-ams-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(first.Verified);
        Assert.False(second.Verified);
        Assert.Equal("nl-ams-wg-001", second.ExitDevice);
    }

    // E2E: the real HTTP probe against a local echo server; no second source is ever asked
    private static async Task<(WebApplication App, string Base)> StartServerAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return (app, app.Urls.First().TrimEnd('/'));
    }

    private static HttpVpnSelfTestProbe ProbeFor(string echoUrl) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = echoUrl }).Build());

    private const string EchoWithoutAsn = """{"ip":"2001:db8::1:e01d","country":"The Netherlands","country_iso":"NL"}""";

    [Fact]
    public async Task HttpProbe_WhenTheEchoHasNoAsn_ReportsNoneAndMakesOnlyTheEchoRequest()
    {
        // Arrange
        var requests = new RequestCounter();
        var (app, baseUrl) = await StartServerAsync(a => a.MapGet("/{**path}", () => { requests.Hit(); return Results.Content(EchoWithoutAsn, "application/json"); }));
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Null(result.Asn);
        Assert.Equal("none", result.AsnSource);
        Assert.Equal("NL", result.CountryIso);
        Assert.Equal(1, requests.Count);
    }

    [Fact]
    public async Task HttpProbe_ThroughTheGuard_VerifiesAFirstPossumShapedExitAndRefusesTheHostsOwnAddress()
    {
        // Arrange
        var exitIp = "2001:db8::1:e01d";
        var (app, baseUrl) = await StartServerAsync(a => a.MapGet("/echo", () => Results.Content("{\"ip\":\"" + exitIp + "\",\"country\":\"The Netherlands\",\"country_iso\":\"NL\"}", "application/json")));
        await using var _ = app;
        var real = ProbeFor(baseUrl + "/echo");
        var different = new ScriptedProbe(proxy => proxy is null ? Task.FromResult(HostDirect) : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None));
        var sameAsHostSpelledDifferently = new VpnSelfTestProbeResult(true, false, "2001:0DB8:0:0:0:0:1:E01D", null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL");
        var sameAsHost = new ScriptedProbe(proxy => proxy is null ? Task.FromResult(sameAsHostSpelledDifferently) : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None));

        // Act
        var accepted = await new VpnEgressGuard(different, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now))
            .VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);
        var refused = await new VpnEgressGuard(sameAsHost, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now))
            .VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(accepted.Verified);
        Assert.False(refused.Verified);
        Assert.Contains("equals this host's direct IP", refused.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpProbe_WhenTheEchoAnswersTextInsteadOfAnAddress_IsNotOkAndTheGuardRefuses()
    {
        // Arrange
        var (app, baseUrl) = await StartServerAsync(a => a.MapGet("/echo", () => Results.Content("""{"ip":"rate limited","country":"Exitland"}""", "application/json")));
        await using var _ = app;
        var real = ProbeFor(baseUrl + "/echo");
        var probe = new ScriptedProbe(proxy => proxy is null ? Task.FromResult(HostDirect) : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var result = await real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }
    private sealed class RequestCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Hit() => Interlocked.Increment(ref _count);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ScriptedProbe(Func<Uri?, Task<VpnSelfTestProbeResult>> respond) : IVpnSelfTestProbe
    {
        public int Calls { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            Calls++;
            return respond(proxyUrl);
        }
    }
}