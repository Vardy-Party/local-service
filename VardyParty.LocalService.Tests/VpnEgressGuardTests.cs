using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

public sealed class VpnEgressGuardTests
{
    private const string Proxy = "http://127.0.0.1:3128";

    private static readonly DateTimeOffset Now = new(2026, 12, 6, 18, 40, 0, TimeSpan.Zero);

    private static VpnSelfTestProbeResult Echo(string ip, string country, string asn, bool viaVpn = true) =>
        new(true, viaVpn, ip, null, null, country, null, Asn: asn, AsnOrg: "org");

    private static VpnSelfTestProbeResult Failed(bool viaVpn) =>
        new(false, viaVpn, null, null, null, null, "probe returned 429 from the echo host");

    private static readonly VpnSelfTestProbeResult HostDirect = Echo("81.2.3.4", "United Kingdom", "AS2856", viaVpn: false);

    private static readonly VpnSelfTestProbeResult FranceExit = Echo("138.199.15.162", "France", "AS9009");

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_AnotherCountryAndNetwork_IsVerified()
    {
        // Arrange
        var generic = Echo("138.199.15.162", "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Error);
        Assert.Equal("France", check.Country);
        Assert.Equal("TV", check.ExitDevice);
        Assert.Equal("81.2.3.4", check.DirectIp);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_SameIpAsTheHost_FailsClosed()
    {
        // Arrange
        var generic = Echo("81.2.3.4", "United Kingdom", "AS2856");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("direct IP", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_SameCountryAndNetworkAsTheHost_FailsClosed()
    {
        // Arrange
        var generic = Echo("81.9.9.9", "United Kingdom", "AS2856");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Contains("country and network", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_ProviderSaysNotAnExit_FailsClosed()
    {
        // Arrange
        var provider = new VpnSelfTestProbeResult(false, true, "5.6.7.8", null, null, "France", "egress IP 5.6.7.8 is not leaving through the VPN exit");

        // Act
        var check = VpnEgressGuard.Judge(Echo("5.6.7.8", "France", "AS1"), provider, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_NoEchoAtAll_FailsClosed()
    {
        // Arrange
        var failed = Failed(viaVpn: true);

        // Act
        var check = VpnEgressGuard.Judge(failed, null, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.UnverifiedReason, check.Error, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Protocol", "SRV-EG-01")]
    [InlineData(true)]
    [InlineData(false)]
    public void Judge_WhenBaselineMissing_FailsClosed(bool neverRead)
    {
        // Arrange
        var baseline = neverRead ? null : Failed(viaVpn: false);
        var generic = Echo("138.199.15.162", "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, baseline, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.BaselineUnavailableReason, check.Error, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Protocol", "SRV-EG-01")]
    [InlineData("138.199.15.162", VpnEgressGuard.NetworkUnknownReason)]
    [InlineData("81.2.3.4", "egress IP through the VPN equals")]
    public void Judge_WhenGenericFailsAndProviderEchoes_FailsClosedWithoutTheNetworkComparison(string providerIp, string expectedErrorStart)
    {
        // Arrange
        var generic = Failed(viaVpn: true);
        var provider = Echo(providerIp, "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, provider, HostDirect, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(providerIp, check.Ip);
        Assert.Contains(expectedErrorStart, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenEchoOmitsAsnAndTheHostAsnIsKnown_IsVerifiedOnADifferentIp()
    {
        // Arrange — hybrid rule (local-service #41): an unknown exit ASN passes only because the IP differs from the host's.
        var generic = new VpnSelfTestProbeResult(true, true, "138.199.15.162", null, null, "France", null, Asn: null, AsnOrg: null);

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now);

        // Assert
        Assert.True(check.Verified);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenHostAsnIsUnknown_FailsClosed()
    {
        // Arrange
        var hostWithoutAsn = new VpnSelfTestProbeResult(true, false, "81.2.3.4", null, null, "United Kingdom", null, Asn: null, AsnOrg: null);
        var generic = Echo("138.199.15.162", "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, hostWithoutAsn, "TV", Now);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.NetworkUnknownReason, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenBaselineIsReused_RecordsTheAgeAndMarksItStale()
    {
        // Arrange
        var readAt = Now.AddMinutes(-40);
        var generic = Echo("138.199.15.162", "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now, readAt, directStale: true);

        // Assert
        Assert.True(check.Verified);
        Assert.True(check.DirectStale);
        Assert.Equal(2400, check.DirectAgeSeconds);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenEgressDiffersFromHost_CachesTheProofUntilTheTtl()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, _) => proxy is null ? HostDirect : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);

        // Act
        var first = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var second = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(first.Verified);
        Assert.False(first.DirectStale);
        Assert.Equal(0, first.DirectAgeSeconds);
        Assert.Same(first, second);
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_AfterTheVerifiedTtl_ProbesTheProxyAgain()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, _) => proxy is null ? HostDirect : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.UtcNow += VpnEgressGuard.VerifiedTtl;

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_AfterForget_ProbesTheProxyAgain()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, _) => proxy is null ? HostDirect : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        guard.Forget("conn-1");

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenTheEchoFails_FailsClosedAndIsNotCached()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, _) => proxy is null ? HostDirect : Failed(viaVpn: true));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);

        // Act
        var first = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var second = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(first.Verified);
        Assert.StartsWith(VpnEgressGuard.UnverifiedReason, first.Error, StringComparison.Ordinal);
        Assert.False(second.Verified);
        Assert.Same(second, guard.Last);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenHostDirectEgressWasNeverRead_FailsClosed()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, _) => proxy is null ? Failed(viaVpn: false) : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.BaselineUnavailableReason, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenDirectRereadFailsWithinTheMaxAge_ReusesTheLastBaseline()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var directReadable = true;
        var probe = new ScriptedProbe((proxy, _) => proxy is not null ? FranceExit : directReadable ? HostDirect : Failed(viaVpn: false));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        directReadable = false;
        clock.UtcNow += VpnEgressGuard.DirectTtl + TimeSpan.FromMinutes(1);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Equal("81.2.3.4", check.DirectIp);
        Assert.True(check.DirectStale);
        Assert.Equal(1860, check.DirectAgeSeconds); // read at Now, reused 31 minutes later
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenDirectRereadFailsPastTheMaxAge_FailsClosed()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var directReadable = true;
        var probe = new ScriptedProbe((proxy, _) => proxy is not null ? FranceExit : directReadable ? HostDirect : Failed(viaVpn: false));
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        directReadable = false;
        clock.UtcNow += VpnEgressGuard.DirectMaxAge + TimeSpan.FromMinutes(1);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.BaselineUnavailableReason, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenProviderAssertionFailsAndGenericEchoPasses_FailsClosed()
    {
        // Arrange
        var generic = FranceExit;
        var providerFailed = Failed(viaVpn: true);

        // Act
        var check = VpnEgressGuard.Judge(generic, providerFailed, HostDirect, "TV", Now, providerRequired: true);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.ProviderUnavailableReason, check.Error, StringComparison.Ordinal);
        Assert.Contains("429", check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenProviderAssertionIsRequiredButNotRun_FailsClosed()
    {
        // Arrange
        var generic = FranceExit;

        // Act
        var check = VpnEgressGuard.Judge(generic, null, HostDirect, "TV", Now, providerRequired: true);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.ProviderUnavailableReason, check.Error, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public void Judge_WhenProviderAssertionSucceeds_IsUnchangedAndVerified()
    {
        // Arrange
        var generic = FranceExit;
        var provider = Echo("138.199.15.162", "France", "AS9009");

        // Act
        var check = VpnEgressGuard.Judge(generic, provider, HostDirect, "TV", Now, providerRequired: true);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Error);
        Assert.Equal("138.199.15.162", check.Ip);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenProviderAssertionRequestFails_FailsClosedAndIsNotCached()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, mode) => proxy is null
            ? HostDirect
            : mode == VpnEgressProbeMode.ProviderExitAssert ? Failed(viaVpn: true) : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.ProviderExitAssert, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
        Assert.StartsWith(VpnEgressGuard.ProviderUnavailableReason, check.Error, StringComparison.Ordinal);
        Assert.Equal(3, probe.Calls);
    }

    [Fact]
    [Trait("Protocol", "SRV-EG-01")]
    public async Task VerifyAsync_WhenProviderAssertionSucceeds_IsVerified()
    {
        // Arrange
        var clock = new ManualClock(Now);
        var probe = new ScriptedProbe((proxy, mode) => proxy is null
            ? HostDirect
            : mode == VpnEgressProbeMode.ProviderExitAssert ? Echo("138.199.15.162", "France", "AS9009") : FranceExit);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.ProviderExitAssert, CancellationToken.None);

        // Assert
        Assert.True(check.Verified);
        Assert.Null(check.Error);
        Assert.Equal(3, probe.Calls);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class ScriptedProbe(Func<Uri?, VpnEgressProbeMode, VpnSelfTestProbeResult> respond) : IVpnSelfTestProbe
    {
        public int Calls { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(proxyUrl, mode));
        }
    }
}
