using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 56: on a black-holed route in the host's other IP family, the retried read held the guard's gate until the probe timed out,
/// once per retry TTL. A retry that does not answer at once now finishes outside the gate; what it finds drops the proofs given
/// without it.
/// </summary>
public sealed class VpnEgressSlowFamilyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Proxy = "http://127.0.0.1:9";
    private const string HostV4Ip = "198.51.100.7";
    private const string HostV6Ip = "2001:db8::7";

    private static VpnSelfTestProbeResult Host(string ip) => new(true, false, ip, null, null, "Homeland", null, Asn: "AS64500");

    private static VpnSelfTestProbeResult Failed() => new(false, false, null, null, null, null, "timed out");

    /// <summary>The host's IPv4 read and an exit sitting on the host's real IPv6 address; the IPv6 reads are handed out by the test.</summary>
    private sealed class Probe(Func<int, CancellationToken, Task<VpnSelfTestProbeResult>> familyRead) : IVpnSelfTestProbe
    {
        public List<CancellationToken> FamilyAsks { get; } = [];

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null ? Host(HostV4Ip) : new VpnSelfTestProbeResult(true, true, HostV6Ip, null, null, "Exitland", null, Asn: "AS64501"));

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(AddressFamily family, CancellationToken cancellationToken)
        {
            FamilyAsks.Add(cancellationToken);
            return familyRead(FamilyAsks.Count, cancellationToken);
        }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The first read fails; the retry answers only when the test says so.</summary>
    private static (VpnEgressGuard Guard, Probe Probe, ManualClock Clock, TaskCompletionSource<VpnSelfTestProbeResult> Retry) SlowRetry()
    {
        var retry = new TaskCompletionSource<VpnSelfTestProbeResult>();
        var probe = new Probe((ask, _) => ask == 2 ? retry.Task : Task.FromResult(Failed()));
        var clock = new ManualClock(Now);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock) { OtherFamilyRetryGrace = TimeSpan.Zero };
        return (guard, probe, clock, retry);
    }

    private static Task<VpnEgressCheck> Verify(VpnEgressGuard guard, string connection, CancellationToken cancellationToken = default) =>
        guard.VerifyAsync(connection, Proxy, "TV", VpnEgressProbeMode.Generic, cancellationToken);

    // Unit
    [Fact(Timeout = 30000)]
    public async Task ARetryThatHasNotAnswered_DoesNotHoldTheCheck_AndOnlyOneRuns()
    {
        // Arrange
        var (guard, probe, clock, _) = SlowRetry();
        await Verify(guard, "conn-0");
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl;

        // Act
        var first = await Verify(guard, "conn-1");
        clock.Now += VpnEgressGuard.OtherFamilyRetryTtl;
        var second = await Verify(guard, "conn-2");

        // Assert
        Assert.True(first.Verified);
        Assert.True(second.Verified);
        Assert.False(guard.LateOtherFamilyRead.IsCompleted);
        Assert.Equal(2, probe.FamilyAsks.Count);
    }

    // Business rule
    [Fact(Timeout = 30000)]
    public async Task ALateAddress_DropsTheProofsGivenWithoutIt()
    {
        // Arrange
        var (guard, _, clock, retry) = SlowRetry();
        await Verify(guard, "conn-0");
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl;
        await Verify(guard, "conn-1");

        // Act
        retry.SetResult(Host(HostV6Ip));
        await guard.LateOtherFamilyRead;
        var again = await Verify(guard, "conn-1");
        var earlier = await Verify(guard, "conn-0");

        // Assert — the exit is the host's own IPv6 address
        Assert.False(again.Verified);
        Assert.False(earlier.Verified);
    }

    [Fact(Timeout = 30000)]
    public async Task ALateFailure_KeepsTheProofs_AndIsReadAgainAfterTheRetryTtl()
    {
        // Arrange
        var (guard, probe, clock, retry) = SlowRetry();
        await Verify(guard, "conn-0");
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl;
        var proof = await Verify(guard, "conn-1");

        // Act
        retry.SetException(new HttpRequestException("reset"));
        await guard.LateOtherFamilyRead;
        var cached = await Verify(guard, "conn-1");
        clock.Now += VpnEgressGuard.OtherFamilyRetryTtl;
        await Verify(guard, "conn-2");

        // Assert
        Assert.Same(proof, cached);
        Assert.Equal(3, probe.FamilyAsks.Count);
    }

    [Fact(Timeout = 30000)]
    public async Task ARequestThatLeaves_DoesNotCancelTheRead()
    {
        // Arrange
        var (guard, probe, clock, retry) = SlowRetry();
        await Verify(guard, "conn-0");
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl;
        using var client = new CancellationTokenSource();
        await client.CancelAsync();

        // Act
        var gone = () => guard.EvaluateAsync(Proxy, "TV", VpnEgressProbeMode.Generic, client.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(gone);
        Assert.False(probe.FamilyAsks[^1].IsCancellationRequested);
        retry.TrySetResult(Failed());
    }

    // End to end: the real forced-family probe against a real socket that accepts and never answers, with the default grace.
    [Fact(Timeout = 60000)]
    public async Task ASilentEchoInTheOtherFamily_DoesNotHoldTheCheck()
    {
        // Arrange
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var real = new HttpVpnSelfTestProbe(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vpn:SelfTestProbeUrl"] = $"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/json"
        }).Build());
        var probe = new SilentRetryProbe(real);
        var clock = new ManualClock(Now);
        var guard = new VpnEgressGuard(probe, NullLogger<VpnEgressGuard>.Instance, clock);
        await Verify(guard, "conn-0");
        clock.Now = Now + VpnEgressGuard.OtherFamilyRetryTtl;

        // Act
        var check = await Verify(guard, "conn-1");
        var stillReading = !guard.LateOtherFamilyRead.IsCompleted;

        // Assert
        Assert.True(check.Verified);
        Assert.True(stillReading);
        using (var accepted = await silent.AcceptTcpClientAsync())
        {
        }

        await guard.LateOtherFamilyRead;
    }

    /// <summary>An IPv6 host whose first IPv4 read fails and whose retries go to the real probe.</summary>
    private sealed class SilentRetryProbe(HttpVpnSelfTestProbe real) : IVpnSelfTestProbe
    {
        private int _asks;

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            Task.FromResult(proxyUrl is null ? Host(HostV6Ip) : new VpnSelfTestProbeResult(true, true, "203.0.113.9", null, null, "Exitland", null, Asn: "AS64501"));

        public Task<VpnSelfTestProbeResult> ProbeDirectAsync(AddressFamily family, CancellationToken cancellationToken) =>
            ++_asks == 1 ? Task.FromResult(Failed()) : real.ProbeDirectAsync(family, cancellationToken);
    }
}
