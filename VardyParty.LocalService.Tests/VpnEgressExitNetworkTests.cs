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
            "b" => (Exit("AS64501", "echo"), null, (VpnSelfTestProbeResult?)null, false),
            "c" => (Exit(null, "none"), null, HostDirect, false),
            "d" => (Exit("AS64501", "echo"), null, new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "Hostland", null), false),
            _ => (Exit("AS64501", "echo"), (VpnSelfTestProbeResult?)failed, HostDirect, true),
        };

        // Act
        var check = VpnEgressGuard.Judge(generic, provider, direct, "TV", Now, providerRequired: required);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(expected, check.Reason);
    }

    [Fact]
    public void Judge_WhenTheRefusalHasNoCode_ReasonIsNullEvenIfTheProviderTextLooksLikeOne()
    {
        // Arrange
        var provider = new VpnSelfTestProbeResult(false, true, "203.0.113.9", null, null, null, "egress-network-unknown: spoofed by provider text");

        // Act
        var check = VpnEgressGuard.Judge(Exit("AS64501", "echo"), provider, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Null(check.Reason);
    }

    [Fact]
    public void Judge_WhenVerified_ReasonIsNull()
    {
        // Arrange
        var generic = Exit("AS64501", "echo");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Reason);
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

    [Fact]
    public void Judge_WhenTheHostHasOnlyAnameAndTheExitOnlyACode_AndTheNetworkMatches_StillRefuses()
    {
        // Arrange — the loosening the review found: "GB" vs "United Kingdom" must not read as a different country.
        var host = new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "United Kingdom", null, Asn: "AS64500");
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "GB", null, Asn: "AS64500", CountryIso: "GB", AsnSource: "lookup");

        // Act
        var check = VpnEgressGuard.Judge(exit, null, host, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("country and network", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Judge_WhenTheNamesDifferAndNoCodeExists_AndTheNetworkMatches_Verifies()
    {
        // Arrange — provably different countries by real names: the existing rule, unchanged.
        var host = new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "United Kingdom", null, Asn: "AS64500");
        var exit = new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "France", null, Asn: "AS64500");

        // Act
        var check = VpnEgressGuard.Judge(exit, null, host, "TV", Now);

        // Assert
        Assert.True(check.Verified);
    }

    [Fact]
    public async Task VerifyAsync_ForTwoExitsWhoseEchoAnswersTheSameAddress_JudgesEachOnItsOwn()
    {
        // Arrange — the "constant address" case: both exits echo 2001:db8::1:e01d, the second without any network.
        var current = "fr-bod-wg-001";
        var probe = new ScriptedProbe(proxy => proxy is null
            ? HostDirect
            : current == "fr-bod-wg-001" ? Exit("AS64501", "lookup") : Exit(null, "none", "lookup request to lookup.example.test failed"));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var first = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);
        current = "nl-ams-wg-001";
        var second = await guard.VerifyAsync("conn-1", Proxy, "nl-ams-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(first.Verified);
        Assert.False(second.Verified);
        Assert.Equal(VpnEgressGuard.ExitNetworkUnknownReason, second.Reason);
        Assert.Equal("nl-ams-wg-001", second.ExitDevice);
        Assert.Equal(first.Ip, second.Ip);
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
        var asked = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", (string ip) =>
            {
                asked.TrySetResult(ip);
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
        Assert.Equal("Wrongland", result.Country); // the echo's display name is kept; only the code is the lookup's
        Assert.Equal("lookup", result.AsnSource);
        Assert.Equal("2001:db8::1:e01d", await asked.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task HttpProbe_WhenTheEchoHasAnAsn_DoesNotCallTheLookup()
    {
        // Arrange
        var lookups = new LookupCounter();
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content("""{"ip":"203.0.113.9","country":"Exitland","country_iso":"XL","asn":"AS64501","asn_org":"Exit Net"}""", "application/json"));
            a.MapGet("/lookup/{ip}", () => { lookups.Hit(); return Results.NotFound(); });
        });
        await using var _ = app;
        var probe = ProbeFor(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal("echo", result.AsnSource);
        Assert.Equal("AS64501", result.Asn);
        Assert.Equal(0, lookups.Count);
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
        var probe = new ScriptedProbe(null, proxy => proxy is null ? Task.FromResult(HostDirect) : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("lookup", check.AsnSource);
        Assert.Equal("AS64501", check.Asn);
    }

    // Business rule + E2E: the third-party lookup's failure and abuse cases
    private static HttpVpnSelfTestProbe ProbeWith(string echoUrl, string lookupTemplate, int timeoutMs = 0)
    {
        var values = new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = echoUrl, ["Vpn:AsnLookupUrl"] = lookupTemplate };
        if (timeoutMs > 0)
        {
            values["Vpn:AsnLookupTimeoutMs"] = timeoutMs.ToString();
        }

        return new HttpVpnSelfTestProbe(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.1.9")]
    [InlineData("172.16.0.5")]
    [InlineData("100.64.0.1")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.1.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fe80::1%eth0")]
    [InlineData("fc00::1")]
    [InlineData("ff02::1")]
    [InlineData("::ffff:203.0.113.9")]
    [InlineData("::")]
    [InlineData("not an ip")]
    public async Task HttpProbe_WhenTheEchoNamesANonPublicAddress_MakesNoLookupRequest(string echoIp)
    {
        // Arrange
        var lookups = new LookupCounter();
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Json(new { ip = echoIp, country = "Exitland" }));
            a.MapGet("/lookup/{ip}", () => { lookups.Hit(); return Results.Content("""{"org":"AS1 X"}""", "application/json"); });
        });
        await using var _ = app;
        var probe = ProbeWith(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(0, lookups.Count);
        Assert.Null(result.Asn);
        Assert.Equal("none", result.AsnSource);
    }

    [Theory]
    [InlineData("http://lookup.example.test/{ip}", false)] // clear text to a non-loopback host
    [InlineData("https://lookup.example.test/{ip}/json", true)]
    [InlineData("http://127.0.0.1:8080/{ip}", true)] // loopback may use http (tests)
    [InlineData("https://{ip}.lookup.example.test/x", false)] // the address must not steer the host
    [InlineData("https://lookup.example.test/x", false)] // no placeholder
    [InlineData("https://lookup.example.test", false)] // placeholder-free, no path
    [InlineData("https://lookup.example.test?ip={ip}", false)] // query without a path slash is not accepted
    [InlineData("https://lookup.example.test/?ip={ip}", true)]
    [InlineData("ftp://lookup.example.test/{ip}", false)]
    public void BuildLookupUri_AcceptsOnlyHttpsOrLoopbackAndKeepsTheAddressOutOfTheHost(string template, bool accepted)
    {
        // Arrange
        var ip = "203.0.113.9";

        // Act
        var uri = HttpVpnSelfTestProbe.BuildLookupUri(template, ip);

        // Assert
        Assert.Equal(accepted, uri is not null);
        if (uri is not null)
        {
            Assert.DoesNotContain("203.0.113.9", uri.Host, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("500")]
    [InlineData("json")]
    [InlineData("oversize")]
    [InlineData("redirect")]
    [InlineData("noasprefix")]
    public async Task HttpProbe_WhenTheLookupMisbehaves_KeepsTheEchoAndGivesNoAsn(string behaviour)
    {
        // Arrange
        var redirected = new LookupCounter();
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/other", () => { redirected.Hit(); return Results.Content("""{"org":"AS64501 Exit Net","country":"XL"}""", "application/json"); });
            a.MapGet("/lookup/{ip}", () => behaviour switch
            {
                "500" => Results.StatusCode(503),
                "json" => Results.Content("not json", "application/json"),
                "oversize" => Results.Content("{\"org\":\"AS64501 Exit Net\",\"pad\":\"" + new string('x', 64 * 1024) + "\"}", "application/json"),
                "redirect" => Results.Redirect("/other"),
                _ => Results.Content("""{"org":"Exit Net","country":"XL"}""", "application/json"),
            });
        });
        await using var _ = app;
        var probe = ProbeWith(baseUrl + "/echo", baseUrl + "/lookup/{ip}");

        // Act
        var result = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Null(result.Asn);
        Assert.Equal("none", result.AsnSource);
        Assert.Equal(0, redirected.Count);
        if (behaviour != "noasprefix")
        {
            Assert.False(string.IsNullOrWhiteSpace(result.AsnLookupError));
        }
    }

    [Fact]
    public async Task HttpProbe_WhenTheLookupTimesOut_FailsTheLookupWithoutHangingAndTheGuardRefusesWithTheExitReason()
    {
        // Arrange
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", async (HttpContext context) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
                return Results.Ok();
            });
        });
        await using var _ = app;
        var real = ProbeWith(baseUrl + "/echo", baseUrl + "/lookup/{ip}", timeoutMs: 300);
        var probe = new ScriptedProbe(null, proxy => proxy is null ? Task.FromResult(HostDirect) : real.ProbeAsync(null, VpnEgressProbeMode.Generic, CancellationToken.None));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, new FixedClock(Now));

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "fr-bod-wg-001", VpnEgressProbeMode.Generic, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.ExitNetworkUnknownReason, check.Reason);
        Assert.Contains("failed", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HttpProbe_WhenTheCallerCancelsDuringTheLookup_PropagatesTheCancellation()
    {
        // Arrange
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, baseUrl) = await StartServerAsync(a =>
        {
            a.MapGet("/echo", () => Results.Content(EchoWithoutAsn, "application/json"));
            a.MapGet("/lookup/{ip}", async (HttpContext context) =>
            {
                entered.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted);
                return Results.Ok();
            });
        });
        await using var _ = app;
        var probe = ProbeWith(baseUrl + "/echo", baseUrl + "/lookup/{ip}");
        using var cancel = new CancellationTokenSource();
        var running = probe.ProbeAsync(null, VpnEgressProbeMode.Generic, cancel.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class LookupCounter
    {
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public void Hit() => Interlocked.Increment(ref _count);
    }

    private sealed class ScriptedProbe(Func<Uri?, VpnSelfTestProbeResult>? respond, Func<Uri?, Task<VpnSelfTestProbeResult>>? respondAsync = null) : IVpnSelfTestProbe
    {
        public int Calls { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            Calls++;
            return respondAsync is not null ? respondAsync(proxyUrl) : Task.FromResult(respond!(proxyUrl));
        }
    }
}
