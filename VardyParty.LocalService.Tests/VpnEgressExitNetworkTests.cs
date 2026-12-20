using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 40: an exit whose echo has no ASN (ifconfig.co has none, and the wrong country, for Mullvad's IPv6
/// exits) was refused for good. The probe now asks a second source about that IP; the guard stays strict when none answers.
/// </summary>
public sealed class VpnEgressExitNetworkTests
{
    private const string Proxy = "http://127.0.0.1:3128";
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 18, 0, 0, TimeSpan.Zero);

    private static readonly VpnSelfTestProbeResult HostDirect =
        new(true, false, "198.51.100.7", null, null, "Hostland", null, Asn: "AS64500", AsnOrg: "Host Net", CountryIso: "HL", AsnSource: "echo");

    private static VpnSelfTestProbeResult Exit(string? asn, string? asnSource, string? lookupError = null, string? iso = "XL", string country = "Exitland") =>
        new(true, true, "2001:db8::1:e01d", null, null, country, null, Asn: asn, AsnOrg: asn is null ? null : "Exit Net", CountryIso: iso, AsnSource: asnSource, AsnLookupError: lookupError);

    // Unit
    [Fact]
    public void Judge_WhenTheSecondLookupSuppliedTheAsn_Verifies()
    {
        // Arrange
        var generic = Exit("AS64501", "lookup");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "fr-bod-wg-001", Now);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("AS64501", check.Asn);
        Assert.Equal("lookup", check.AsnSource);
        Assert.Null(check.Reason);
    }

    [Fact]
    public void Judge_WhenNoSourceKnowsTheExitNetwork_RefusesWithTheExitNetworkReasonAndTheLookupDetail()
    {
        // Arrange
        var generic = Exit(null, "none", "lookup from lookup.example.test had no ASN");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "fr-bod-wg-001", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.ExitNetworkUnknownReason, check.Reason);
        Assert.Contains("lookup from lookup.example.test had no ASN", check.Error, StringComparison.Ordinal);
        Assert.Equal("none", check.AsnSource);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("egress-exit-network-unknown: no network is known", "egress-exit-network-unknown")]
    [InlineData("egress-unverified: no IP echo", "egress-unverified")]
    [InlineData("egress IP through the VPN equals this host's direct IP 1.2.3.4", null)]
    public void Reason_IsTheCodeBeforeTheColonOrNull(string? error, string? expected)
    {
        // Arrange
        var check = new VpnEgressCheck(false, null, null, null, null, null, null, null, null, null, error, Now);

        // Act
        var reason = check.Reason;

        // Assert
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void Reason_IsNullWhenVerified()
    {
        // Arrange
        var check = new VpnEgressCheck(true, "1.2.3.4", null, null, null, null, null, null, null, null, "egress-unverified: stale", Now);

        // Act
        var reason = check.Reason;

        // Assert
        Assert.Null(reason);
    }

    // Business rule
    [Fact]
    public void Judge_WhenTheLookupNamesTheHostsOwnNetworkAndCountry_StillRefusesAsALeak()
    {
        // Arrange — the lookup answers with a code, the host's echo with a name: they must still match by ISO code.
        var generic = Exit("AS64500", "lookup", iso: "HL", country: "HL");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("country and network", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyAsync_WhenEchoHasNoAsnAndNoLookupAnswers_StaysStrictAndIsNotCached()
    {
        // Arrange
        var probe = new ScriptedProbe(proxy => proxy is null ? HostDirect : Exit(null, "none", "lookup request to lookup.example.test failed"));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var first = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);
        var second = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(first.Verified);
        Assert.False(second.Verified);
        Assert.Equal(VpnEgressGuard.ExitNetworkUnknownReason, second.Reason);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    public async Task VerifyAsync_WhenTheLookupSuppliedTheAsn_VerifiesLikeAnyOtherExit()
    {
        // Arrange
        var probe = new ScriptedProbe(proxy => proxy is null ? HostDirect : Exit("AS64501", "lookup"));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("lookup", guard.Last!.AsnSource);
    }

    // E2E: the real HTTP probe against local echo and lookup servers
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

    private static HttpVpnSelfTestProbe ProbeFor(string echoUrl, string? lookupTemplate)
    {
        var values = new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = echoUrl };
        if (lookupTemplate is not null)
        {
            values["Vpn:AsnLookupUrl"] = lookupTemplate;
        }

        return new HttpVpnSelfTestProbe(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    private const string EchoWithoutAsn = """{"ip":"2001:db8::1:e01d","country":"Wrongland","country_iso":"WL"}""";

    [Fact]
    public async Task HttpProbe_WhenTheEchoHasNoAsn_AsksTheLookupAndTakesItsNetworkAndCountry()
    {
        // Arrange
        string? asked = null;
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", (string ip) =>
            {
                asked = ip;
                return Results.Content("""{"ip":"2001:db8::1:e01d","country":"XL","org":"AS64501 Exit Net"}""", "application/json");
            });
        });
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal("AS64501", result.Asn);
        Assert.Equal("Exit Net", result.AsnOrg);
        Assert.Equal("XL", result.CountryIso);
        Assert.Equal("XL", result.Country);
        Assert.Equal("lookup", result.AsnSource);
        Assert.Equal("2001:db8::1:e01d", asked);
    }

    [Fact]
    public async Task HttpProbe_WhenTheEchoHasAnAsn_DoesNotCallTheLookup()
    {
        // Arrange
        var lookups = 0;
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content("""{"ip":"203.0.113.9","country":"Exitland","country_iso":"XL","asn":"AS64501","asn_org":"Exit Net"}""", "application/json"));
            a.MapGet("/lookup/{ip}", () => { lookups++; return Results.NotFound(); });
        });
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal("echo", result.AsnSource);
        Assert.Equal("AS64501", result.Asn);
        Assert.Equal(0, lookups);
    }

    [Fact]
    public async Task HttpProbe_WhenTheLookupFails_KeepsTheEchoAndSaysWhy()
    {
        // Arrange
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", () => Results.StatusCode(429));
        });
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Null(result.Asn);
        Assert.Equal("none", result.AsnSource);
        Assert.Contains("429", result.AsnLookupError, StringComparison.Ordinal);
        Assert.Equal("Wrongland", result.Country);
    }

    [Fact]
    public async Task HttpProbe_WhenOnlyAProbeUrlIsConfigured_MakesNoThirdPartyLookup()
    {
        // Arrange
        var (app, baseUrl) = await StartServerAsync(a => a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json")));
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo", lookupTemplate: null);

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Null(result.Asn);
        Assert.Equal("none", result.AsnSource);
        Assert.Null(result.AsnLookupError);
    }

    [Fact]
    public async Task HttpProbe_ThroughTheGuard_VerifiesAnExitWhoseEchoHasNoAsn()
    {
        // Arrange — the reported case end to end: echo without ASN, lookup supplies it, host direct differs.
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", () => Results.Content("""{"country":"XL","org":"AS64501 Exit Net"}""", "application/json"));
        });
        await using var _ = app;
        var real = ProbeFor(baseUrl + "/echo", baseUrl + "/lookup/{ip}");
        var probe = new ScriptedProbe(proxy => proxy is null ? HostDirect : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None).GetAwaiter().GetResult());
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("lookup", check.AsnSource);
        Assert.Equal("AS64501", check.Asn);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ScriptedProbe(Func<Uri?, VpnSelfTestProbeResult> respond) : IVpnSelfTestProbe
    {
        public int Calls { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(proxyUrl));
        }
    }
}