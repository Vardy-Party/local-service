using System.Net;
using System.Text.Json;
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
/// local-service #116: one unanswered lookup must not refuse play. The check is retried inside one time limit, a proof belongs to
/// one exit, and /play and the self-test answer alike.
/// </summary>
public sealed class VpnEgressRetryAndProofTests : IAsyncDisposable
{
    private const string Proxy = "http://127.0.0.1:3128";
    private const string HostIp = "198.51.100.7";
    private const string ExitIp = "203.0.113.9";
    private const string HostBody = """{"ip":"198.51.100.7","country":"Hostland","country_iso":"HL","asn":"AS64500"}""";
    private const string ExitBody = """{"ip":"203.0.113.9","country":"Exitland","country_iso":"XL","asn":"AS64501","mullvad_exit_ip":true}""";

    private static readonly Uri SiteA = new("https://one.example.test/json");
    private static readonly Uri SiteB = new("https://two.example.test/json");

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

    public ValueTask DisposeAsync() => _tunnel.DisposeAsync();

    // Unit: the order of the tries, with a fake clock

    [Fact]
    public async Task TwoSites_AreEachAskedTwice_WithOnePauseBetweenTheRounds()
    {
        // Arrange
        var clock = new JumpingClock();
        var asked = new List<(Uri Site, TimeSpan At)>();

        // Act
        var result = await HttpVpnSelfTestProbe.AskSitesAsync(
            [SiteA, SiteB], 2, TimeSpan.FromSeconds(20), clock,
            (site, _, _) =>
            {
                asked.Add((site, clock.Elapsed));
                return Task.FromResult(NoAnswer(site.Host));
            },
            CancellationToken.None);

        // Assert
        Assert.Equal([SiteA, SiteB, SiteA, SiteB], asked.Select(a => a.Site));
        Assert.Equal(TimeSpan.Zero, asked[1].At);
        Assert.Equal(HttpVpnSelfTestProbe.RetryPause, asked[2].At);
        Assert.Equal(SiteA.Host, result.Error);
    }

    [Theory]
    [InlineData(1, HttpVpnSelfTestProbe.GenericRounds)]
    [InlineData(2, HttpVpnSelfTestProbe.GenericRounds)]
    [InlineData(1, HttpVpnSelfTestProbe.ProviderTries)]
    public async Task EveryTryHanging_StaysInsideTheTimeOfOneCheck(int sites, int rounds)
    {
        // Arrange
        var clock = new JumpingClock();
        var tries = 0;

        // Act
        await HttpVpnSelfTestProbe.AskSitesAsync(
            new[] { SiteA, SiteB }.Take(sites).ToArray(), rounds, VpnEgressGuard.CheckBudget, clock,
            (_, timeout, _) =>
            {
                tries++;
                clock.Elapsed += timeout;
                return Task.FromResult(NoAnswer("timed out"));
            },
            CancellationToken.None);

        // Assert
        Assert.Equal(sites * rounds, tries);
        Assert.True(clock.Elapsed <= VpnEgressGuard.CheckBudget, clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, false)]
    public async Task AnAnswerThatShowsAnAddress_EndsTheTries(int answeringTry, bool passes)
    {
        // Arrange
        var tries = 0;

        // Act
        var result = await HttpVpnSelfTestProbe.AskSitesAsync(
            [SiteA, SiteB], 2, VpnEgressGuard.CheckBudget, new JumpingClock(),
            (_, _, _) => Task.FromResult(++tries < answeringTry
                ? NoAnswer("down")
                : new VpnSelfTestProbeResult(passes, true, ExitIp, null, null, null, null)),
            CancellationToken.None);

        // Assert
        Assert.Equal(answeringTry, tries);
        Assert.Equal(ExitIp, result.Ip);
        Assert.Equal(passes, result.Ok);
    }

    [Fact]
    public async Task TheProviderCheck_IsTriedThreeTimes()
    {
        // Arrange
        var asks = 0;
        var (app, url) = await StartAsync(map => map.MapGet("/down", () =>
        {
            Interlocked.Increment(ref asks);
            return Results.StatusCode(503);
        }));
        await using var _ = app;

        // Act
        var result = await ProbeFor(url + "/down").ProbeAsync(null, VpnEgressProbeMode.ProviderExitAssert, CancellationToken.None);

        // Assert
        Assert.False(result.Ok);
        Assert.Equal(HttpVpnSelfTestProbe.ProviderTries, asks);
    }

    [Fact]
    public async Task TheGenericAndProviderLookups_RunSideBySide()
    {
        // Arrange — the generic lookup only ends once the provider lookup has been asked.
        var probe = new GatedProbe();
        var guard = Guard(probe);

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.ProviderExitAssert, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(check.Verified);
    }

    [Fact]
    public async Task ALookupThatNeverEnds_IsGivenUpAtTheTimeLimit()
    {
        // Arrange
        var clock = new BudgetClock();
        var probe = new ScriptedProbe { Hang = true };
        var running = Guard(probe, clock).VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var endedEarly = running.IsCompleted;

        // Act — the exit has all of the check's time, the host's address having taken none.
        clock.Expire(VpnEgressGuard.CheckBudget);
        var check = await running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.False(endedEarly);
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }

    // Unit: verdicts

    [Theory]
    [InlineData(VpnEgressGuard.SameAddressReason, VpnEgressVerdict.Refused)]
    [InlineData(VpnEgressGuard.SameNetworkReason, VpnEgressVerdict.Refused)]
    [InlineData(VpnEgressGuard.NotProviderExitReason, VpnEgressVerdict.Refused)]
    [InlineData(VpnEgressGuard.UnverifiedReason, VpnEgressVerdict.NotChecked)]
    [InlineData(VpnEgressGuard.ProviderUnavailableReason, VpnEgressVerdict.NotChecked)]
    [InlineData(VpnEgressGuard.BaselineUnavailableReason, VpnEgressVerdict.NotChecked)]
    [InlineData(VpnEgressGuard.NetworkUnknownReason, VpnEgressVerdict.NotChecked)]
    [InlineData(VpnEgressGuard.ExitNetworkUnknownReason, VpnEgressVerdict.NotChecked)]
    public void OnlyAnAnswerThatShowsTheExitIsWrong_IsARefusal(string reason, VpnEgressVerdict expected)
    {
        // Arrange
        var check = new VpnEgressCheck(false, null, null, null, null, null, null, null, null, null, "x", DateTimeOffset.UnixEpoch, Reason: reason);

        // Act
        var verdict = VpnEgressGuard.VerdictOf(check);

        // Assert
        Assert.Equal(expected, verdict);
    }

    // Unit: the proof is dropped on each identity change

    [Theory]
    [InlineData("server-key")]
    [InlineData("endpoint")]
    [InlineData("claim")]
    [InlineData("owner-tunnel")]
    [InlineData("tunnel")]
    [InlineData("gone")]
    public async Task AChangedExit_NeedsANewPass(string changed)
    {
        // Arrange
        var identity = new VpnExitIdentity("key", "192.0.2.10:51820", 1, 10, 20);
        VpnExitIdentity? now = identity;
        var probe = new ScriptedProbe();
        var guard = Guard(probe);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None, () => now);
        probe.ExitDown = true;
        now = changed switch
        {
            "server-key" => identity with { ServerKey = "other" },
            "endpoint" => identity with { Endpoint = "192.0.2.11:51820" },
            "claim" => identity with { Claim = 2 },
            "owner-tunnel" => identity with { OwnerTunnel = 11 },
            "tunnel" => identity with { Tunnel = 21 },
            _ => null,
        };

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None, () => now);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }

    [Fact]
    public async Task AnExitThatChangesDuringTheCheck_IsNotProven()
    {
        // Arrange
        var claim = 0L;
        var guard = Guard(new ScriptedProbe());

        // Act
        var check = await guard.VerifyAsync(
            "conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None,
            () => new VpnExitIdentity("key", "192.0.2.10:51820", claim++, 10, 20));

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
    }

    // Business rules

    [Theory]
    [InlineData(VpnEgressProbeMode.Generic)]
    [InlineData(VpnEgressProbeMode.ProviderExitAssert)]
    public async Task OneFailedLookup_NeverRefusesPlay(VpnEgressProbeMode mode)
    {
        // Arrange — the host read answers, then exactly one lookup through the tunnel fails.
        var asks = 0;
        var (app, url) = await StartAsync(map =>
        {
            map.MapGet("/host", () => Results.Content(HostBody, "application/json"));
            map.MapGet("/exit", () => Interlocked.Increment(ref asks) == 1
                ? Results.StatusCode(503)
                : Results.Content(ExitBody, "application/json"));
        });
        await using var _ = app;

        // Act
        var check = await Guard(new SplitProbe(ProbeFor(url + "/host"), ProbeFor(url + "/exit"), new Uri(_tunnel.ProxyUrl)))
            .VerifyAsync("conn-1", _tunnel.ProxyUrl, "TV", mode, CancellationToken.None);

        // Assert
        Assert.True(check.Verified, check.Error);
    }

    [Theory]
    [InlineData(VpnEgressProbeMode.Generic)]
    [InlineData(VpnEgressProbeMode.ProviderExitAssert)]
    public async Task WithNoEarlierPassAndNoAnswer_PlayIsAlwaysRefused(VpnEgressProbeMode mode)
    {
        // Arrange
        var guard = Guard(new ScriptedProbe { ExitDown = true });

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);

        // Assert
        Assert.False(check.Verified);
    }

    [Fact]
    public async Task AnUnansweredSelfTest_LeavesThePass_AndReportsItHeld_WhilePlayStillUsesIt()
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;
        clock.Now += TimeSpan.FromMinutes(2);

        // Act
        var selfTest = await guard.SelfTestAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(selfTest.Verified);
        Assert.Equal(TimeSpan.FromMinutes(2), selfTest.HeldAge);
        Assert.True(play.Verified);
        Assert.Equal(VpnEgressVerdict.Held, guard.State(null)!.Verdict);
    }

    // Unit: which codes are held

    [Theory]
    [InlineData("unanswered", VpnEgressProbeMode.Generic, true)]
    [InlineData("provider-unanswered", VpnEgressProbeMode.ProviderExitAssert, true)]
    [InlineData("generic-unanswered", VpnEgressProbeMode.ProviderExitAssert, false)]
    [InlineData("baseline", VpnEgressProbeMode.Generic, false)]
    [InlineData("other-address", VpnEgressProbeMode.ProviderExitAssert, false)]
    [InlineData("not-public", VpnEgressProbeMode.Generic, false)]
    [InlineData("host-address", VpnEgressProbeMode.Generic, false)]
    [InlineData("host-network", VpnEgressProbeMode.Generic, false)]
    [InlineData("not-a-provider-exit", VpnEgressProbeMode.ProviderExitAssert, false)]
    public async Task AfterTheProofsLifetime_OnlyAnUnansweredLookupIsHeld(string failure, VpnEgressProbeMode mode, bool held)
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new HoldProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);
        probe.Failure = failure;
        if (failure == "baseline")
        {
            // The host's address cannot be read again: it is reused for a while (renewing the proof), and then too old.
            clock.Now += VpnEgressGuard.DirectMaxAge - TimeSpan.FromMinutes(1);
            await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);
        }

        clock.Now += VpnEgressGuard.VerifiedTtl;

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);

        // Assert
        Assert.Equal(held, check.Verified);
        Assert.Equal(held, VpnEgressGuard.VerdictOf(check) == VpnEgressVerdict.Held);
    }

    // Business rules: expiry

    [Theory]
    [InlineData(15 * 60, true)]
    [InlineData((15 * 60) + 1, false)]
    public async Task APassIsHeldForFifteenMinutes_FromTheLastRealPass(int secondsLater, bool allowed)
    {
        // Arrange — a held answer on the way does not renew the pass.
        var clock = new ManualClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;
        clock.Now += TimeSpan.FromMinutes(10);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        clock.Now = DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(secondsLater);

        // Act
        var selfTest = await guard.SelfTestAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.Equal(allowed, selfTest.Verified);
        Assert.Equal(allowed, play.Verified);
        var state = guard.State(null)!;
        Assert.Equal(allowed ? VpnEgressVerdict.Held : VpnEgressVerdict.NotChecked, state.Verdict);
        Assert.Equal(DateTimeOffset.UnixEpoch, state.ProvenAtUtc);
    }

    [Fact]
    public async Task AHeldStatus_IsNotReportedAfterTheLimit_WithoutANewCheck()
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;
        clock.Now += TimeSpan.FromMinutes(10);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Act
        clock.Now += TimeSpan.FromMinutes(10);
        var state = guard.State(null)!;

        // Assert
        Assert.Equal(VpnEgressVerdict.NotChecked, state.Verdict);
        Assert.False(state.Check.Verified);
    }

    // A slow or silent host-side read never stops the exit being asked

    [Theory]
    [InlineData(ExitIp, null)]
    [InlineData(HostIp, VpnEgressGuard.SameAddressReason)]
    public async Task AHangingHostRead_WithAReusableAddress_StillAsksTheExit(string exitShows, string? refusal)
    {
        // Arrange — a pass, then the host-side read stops answering while the tunnel answers.
        var clock = new BudgetClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.HostHangs = true;
        probe.Exit = exitShows;
        clock.Now += VpnEgressGuard.DirectTtl + TimeSpan.FromMinutes(1);
        probe.ExitAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Act — the exit is asked while the host read still hangs; the host read ends with the check.
        clock.Expire(VpnEgressGuard.HostHeadStart);
        await probe.ExitAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Expire(VpnEgressGuard.CheckBudget);
        var check = await running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(refusal, check.Reason);
        Assert.Equal(refusal is null, check.Verified);
        Assert.Null(check.HeldAge);
    }

    [Fact]
    public async Task AHangingHostRead_WithNothingToReuse_StillAsksTheExit()
    {
        // Arrange
        var clock = new BudgetClock();
        var probe = new ScriptedProbe { HostHangs = true, ExitAsked = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var running = Guard(probe, clock).VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Act
        clock.Expire(VpnEgressGuard.HostHeadStart);
        await probe.ExitAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        clock.Expire(VpnEgressGuard.CheckBudget);
        var check = await running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, probe.ExitReads);
        Assert.Equal(VpnEgressGuard.BaselineUnavailableReason, check.Reason);
    }

    // Business rule: a check site that never answers does not cost the host its address

    [Fact]
    public async Task TheFirstHostSiteHanging_AndTheOtherFamilyHanging_PlayIsStillVerified()
    {
        // Arrange — real tries against a site that accepts and never answers; the other family takes all of its own time.
        var (app, url) = await StartAsync(map =>
        {
            map.MapGet("/hang", async (HttpContext http) => await Task.Delay(Timeout.Infinite, http.RequestAborted));
            map.MapGet("/host", () => Results.Content(HostBody, "application/json"));
        });
        await using var _ = app;
        var direct = new HttpVpnSelfTestProbe(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Vpn:SelfTestProbeUrl"] = url + "/hang",
            ["Vpn:SelfTestFallbackProbeUrl"] = url + "/host",
        }).Build());

        // Act
        var check = await Guard(new SlowFamilyProbe(direct))
            .VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(40));

        // Assert
        Assert.True(check.Verified, check.Error);
    }

    // Unit: the size of the tries

    [Fact]
    public async Task TheHostsTries_LeaveRoomForTheOtherFamilyRead()
    {
        // Arrange
        var clock = new JumpingClock();

        // Act
        await HttpVpnSelfTestProbe.AskSitesAsync(
            [SiteA, SiteB], HttpVpnSelfTestProbe.GenericRounds, HttpVpnSelfTestProbe.HostProbeTimeout, clock,
            (_, timeout, _) =>
            {
                clock.Elapsed += timeout;
                return Task.FromResult(NoAnswer("timed out"));
            },
            CancellationToken.None);

        // Assert
        Assert.True(clock.Elapsed + HttpVpnSelfTestProbe.FamilyProbeTimeout < VpnEgressGuard.CheckBudget, clock.Elapsed.ToString());
    }

    [Theory]
    [InlineData(2, HttpVpnSelfTestProbe.GenericRounds, 8)]
    [InlineData(1, HttpVpnSelfTestProbe.ProviderTries, 16)]
    public async Task ASlowTunnelsFirstAnswer_HasALongTry(int sites, int rounds, int seconds)
    {
        // Arrange — an answer that needs this long, on the first site.
        var needed = TimeSpan.FromSeconds(seconds);
        var tries = 0;

        // Act
        var result = await HttpVpnSelfTestProbe.AskSitesAsync(
            new[] { SiteA, SiteB }.Take(sites).ToArray(), rounds, VpnEgressGuard.CheckBudget, new JumpingClock(),
            (_, timeout, _) =>
            {
                tries++;
                return Task.FromResult(timeout >= needed ? new VpnSelfTestProbeResult(true, true, ExitIp, null, null, null, null) : NoAnswer("timed out"));
            },
            CancellationToken.None);

        // Assert
        Assert.True(result.Ok);
        Assert.Equal(1, tries);
    }

    // Business rule: an address seen through the one exit counts for every connection

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherAddressSeenByOneConnection_DropsTheOthersPass(bool secondPasses)
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.Exit = "203.0.113.77";
        probe.ExitNetwork = secondPasses ? "AS64501" : null;
        probe.HostNetworkUnknown = !secondPasses;
        clock.Now += secondPasses ? TimeSpan.Zero : VpnEgressGuard.DirectTtl;
        await guard.SelfTestAsync("conn-2", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;
        probe.HostNetworkUnknown = false;
        clock.Now = DateTimeOffset.UnixEpoch + VpnEgressGuard.VerifiedTtl;

        // Act
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(play.Verified);
    }

    // Business rule: the clock

    [Theory]
    [InlineData(-60, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, 16)]
    [InlineData(6, 16)]
    public async Task ChangingTheClock_DoesNotLengthenAPass(int wallMinutes, int elapsedMinutes)
    {
        // Arrange
        var clock = new BudgetClock();
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;
        clock.Now += TimeSpan.FromMinutes(wallMinutes);
        clock.Expire(TimeSpan.FromMinutes(elapsedMinutes));

        // Act
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        var selfTest = await guard.SelfTestAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(play.Verified);
        Assert.False(selfTest.Verified);
    }

    // Unit: an exit that cannot be named

    [Fact]
    public async Task AnExitThatCannotBeNamed_IsNotProven()
    {
        // Arrange
        var guard = Guard(new ScriptedProbe());

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None, () => null);

        // Assert
        Assert.False(check.Verified);
        Assert.Equal(VpnEgressGuard.UnverifiedReason, check.Reason);
        Assert.Null(guard.State(null)!.ProvenAtUtc);
    }

    // Unit: a pass dropped by another request while the self-test reads it

    [Fact]
    public async Task APassDroppedWhileTheSelfTestReadsIt_DoesNotFailTheSelfTest()
    {
        // Arrange — the third time the self-test names the exit, a play for another exit drops the pass.
        var identity = new VpnExitIdentity("key", "192.0.2.10:51820", 1, 10, 20);
        var probe = new HoldProbe();
        var guard = Guard(probe);
        const VpnEgressProbeMode Mode = VpnEgressProbeMode.ProviderExitAssert;
        await guard.VerifyAsync("conn-1", Proxy, "TV", Mode, CancellationToken.None, () => identity);
        probe.Failure = "generic-unanswered";
        var asks = 0;
        Task? play = null;
        using var stop = new CancellationTokenSource();
        VpnExitIdentity? Named()
        {
            if (++asks == 3)
            {
                play = guard.VerifyAsync("conn-1", Proxy, "TV", Mode, stop.Token, () => identity with { Claim = 2 });
            }

            return identity;
        }

        // Act
        var selfTest = await guard.SelfTestAsync("conn-1", Proxy, "TV", Mode, CancellationToken.None, Named);

        // Assert
        Assert.NotNull(selfTest.HeldAge);
        Assert.NotNull(play);
        await play;
    }

    // Business rule: held is reported only while play would allow it

    [Theory]
    [InlineData("baseline", VpnEgressProbeMode.Generic, VpnEgressGuard.BaselineUnavailableReason)]
    [InlineData("generic-unanswered", VpnEgressProbeMode.ProviderExitAssert, VpnEgressGuard.NetworkUnknownReason)]
    public async Task AHeldSelfTestForACodePlayNeverHolds_IsNotHeldAfterTheProofsLifetime(string failure, VpnEgressProbeMode mode, string reason)
    {
        // Arrange
        var clock = new ManualClock();
        var probe = new HoldProbe();
        var guard = Guard(probe, clock);
        probe.Failure = null;
        await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);
        probe.Failure = failure;
        if (failure == "baseline")
        {
            clock.Now += VpnEgressGuard.DirectMaxAge - TimeSpan.FromMinutes(1);
            await guard.VerifyAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);
            clock.Now += TimeSpan.FromMinutes(2);
        }

        var selfTest = await guard.SelfTestAsync("conn-1", Proxy, "TV", mode, CancellationToken.None);
        var inside = guard.State(null)!.Verdict;

        // Act
        clock.Now += VpnEgressGuard.VerifiedTtl;
        var after = guard.State(null)!;

        // Assert
        Assert.NotNull(selfTest.HeldAge);
        Assert.Equal(VpnEgressVerdict.Held, inside);
        Assert.Equal(VpnEgressVerdict.NotChecked, after.Verdict);
        Assert.Equal(reason, after.Check.Reason);
    }

    // Business rule: exit change

    [Theory]
    [InlineData("server-key")]
    [InlineData("endpoint")]
    [InlineData("claim")]
    [InlineData("owner-tunnel")]
    [InlineData("tunnel")]
    public async Task APassIsNeverHeldForAChangedExit(string changed)
    {
        // Arrange
        var clock = new ManualClock();
        var identity = new VpnExitIdentity("key", "192.0.2.10:51820", 1, 10, 20);
        var now = identity;
        var probe = new ScriptedProbe();
        var guard = Guard(probe, clock);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None, () => now);
        probe.ExitDown = true;
        clock.Now += TimeSpan.FromMinutes(6);
        now = changed switch
        {
            "server-key" => identity with { ServerKey = "other" },
            "endpoint" => identity with { Endpoint = "192.0.2.11:51820" },
            "claim" => identity with { Claim = 2 },
            "owner-tunnel" => identity with { OwnerTunnel = 11 },
            _ => identity with { Tunnel = 21 },
        };

        // Act
        var check = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None, () => now);

        // Assert
        Assert.False(check.Verified);
    }

    // Business rule: refusal
    [Fact]
    public async Task ARefusal_DropsEveryConnectionsPass_AndIsNeverHeldOver()
    {
        // Arrange
        var probe = new ScriptedProbe();
        var guard = Guard(probe);
        await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.Exit = HostIp;
        await guard.SelfTestAsync("conn-2", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;

        // Act
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.False(play.Verified);
        Assert.Null(guard.State(null)!.ProvenAtUtc);
    }

    [Fact]
    public async Task APassingSelfTest_IsThePassPlayUses()
    {
        // Arrange
        var probe = new ScriptedProbe();
        var guard = Guard(probe);
        await guard.SelfTestAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);
        probe.ExitDown = true;

        // Act
        var play = await guard.VerifyAsync("conn-1", Proxy, "TV", VpnEgressProbeMode.Generic, CancellationToken.None);

        // Assert
        Assert.True(play.Verified);
    }

    // E2E: the real host, real probe, fake check sites

    [Fact]
    public async Task PlayAndSelfTest_AgreeWhileTheSitesFailRecoverAndShowTheHostsAddress()
    {
        // Arrange
        var exit = "down";
        var (app, url) = await StartAsync(map =>
        {
            map.MapGet("/host", () => Results.Content(HostBody, "application/json"));
            map.MapGet("/exit", () => exit switch
            {
                "down" => Results.StatusCode(503),
                "host" => Results.Content(HostBody, "application/json"),
                _ => Results.Content(ExitBody, "application/json"),
            });
        });
        await using var _ = app;
        var connection = "retry-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(
            connection, new SplitProbe(ProbeFor(url + "/host"), ProbeFor(url + "/exit"), new Uri(_tunnel.ProxyUrl)));
        await using var host = factory;
        using var tunnel = socket;

        async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path)
        {
            using var request = RealHostVpnFixture.Request(method, path, connection);
            using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        const string Play = "/play/https%3A%2F%2Fexample.test%2Fpage";

        // Act — sites down with no earlier pass, then recovered, then down again, then the exit shows the host's address.
        var playBefore = await SendAsync(HttpMethod.Get, Play);
        var testBefore = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        exit = "up";
        var testUp = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        exit = "down";
        var testUnanswered = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        var playUnanswered = await SendAsync(HttpMethod.Get, Play);
        var statusUnanswered = await SendAsync(HttpMethod.Get, "/vpn");
        exit = "host";
        var testRefused = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        exit = "down";
        var playAfterRefusal = await SendAsync(HttpMethod.Get, Play);
        var statusAfter = await SendAsync(HttpMethod.Get, "/vpn");

        // Assert — a play that passes the egress check ends at the missing plugin (500); a refused one is a 503.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, playBefore.Status);
        Assert.Equal(HttpStatusCode.BadGateway, testBefore.Status);
        Assert.Equal(HttpStatusCode.OK, testUp.Status);
        Assert.Equal(HttpStatusCode.OK, testUnanswered.Status);
        Assert.Contains("got no usable answer", testUnanswered.Body);
        Assert.Equal(0, JsonDocument.Parse(testUnanswered.Body).RootElement.GetProperty("held").GetProperty("ageSeconds").GetInt32() / 60);
        Assert.Equal(JsonValueKind.Null, JsonDocument.Parse(testUp.Body).RootElement.GetProperty("held").ValueKind);
        Assert.Equal(HttpStatusCode.InternalServerError, playUnanswered.Status);
        Assert.Equal("held", Egress(statusUnanswered.Body).GetProperty("verdict").GetString());
        Assert.NotEqual(JsonValueKind.Null, Egress(statusUnanswered.Body).GetProperty("provenAtUtc").ValueKind);
        Assert.Equal(HttpStatusCode.BadGateway, testRefused.Status);
        Assert.Contains(VpnEgressGuard.SameAddressReason, testRefused.Body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, playAfterRefusal.Status);
        Assert.Equal("not-checked", Egress(statusAfter.Body).GetProperty("verdict").GetString());
        Assert.Equal(JsonValueKind.Null, Egress(statusAfter.Body).GetProperty("provenAtUtc").ValueKind);
    }

    [Fact]
    public async Task ThroughTheHost_AHeldPassExpires_EndsWithTheExit_AndNeverFollowsARefusal()
    {
        // Arrange
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow };
        var exit = "up";
        var (app, url) = await StartAsync(map =>
        {
            map.MapGet("/host", () => Results.Content(HostBody, "application/json"));
            map.MapGet("/exit", () => exit switch
            {
                "down" => Results.StatusCode(503),
                "host" => Results.Content(HostBody, "application/json"),
                _ => Results.Content(ExitBody, "application/json"),
            });
        });
        await using var _ = app;
        var connection = "held-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(
            connection, new SplitProbe(ProbeFor(url + "/host"), ProbeFor(url + "/exit"), new Uri(_tunnel.ProxyUrl)), clock: clock);
        await using var host = factory;
        using var tunnel = socket;
        var session = (VpnSession)factory.Services.GetService(typeof(VpnSession))!;
        var token = session.Status(includeToken: true).TunnelToken!;

        async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var content = body is null ? null : System.Net.Http.Json.JsonContent.Create(body);
            using var request = RealHostVpnFixture.Request(method, path, connection, content);
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
            using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            return (response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        const string Play = "/play/https%3A%2F%2Fexample.test%2Fpage";

        // Act — expiry
        var passed = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        exit = "down";
        clock.Now += TimeSpan.FromMinutes(6);
        var playHeld = await SendAsync(HttpMethod.Get, Play);
        var testHeld = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        var statusHeld = await SendAsync(HttpMethod.Get, "/vpn");
        clock.Now += TimeSpan.FromMinutes(10);
        var playExpired = await SendAsync(HttpMethod.Get, Play);
        var testExpired = await SendAsync(HttpMethod.Post, "/vpn/self-test");

        // Act — exit change: a new claim on the same profile
        exit = "up";
        await SendAsync(HttpMethod.Post, "/vpn/self-test");
        var rotated = await SendAsync(HttpMethod.Post, "/vpn/enable", new { listenHost = "192.168.55.21", listenPort = 48733 });
        await SendAsync(HttpMethod.Post, "/vpn/ready", new { ready = true });
        exit = "down";
        clock.Now += TimeSpan.FromMinutes(6);
        var playChanged = await SendAsync(HttpMethod.Get, Play);

        // Act — refusal
        exit = "up";
        await SendAsync(HttpMethod.Post, "/vpn/self-test");
        exit = "host";
        clock.Now += TimeSpan.FromMinutes(6);
        var playRefused = await SendAsync(HttpMethod.Get, Play);
        exit = "down";
        var playAfterRefusal = await SendAsync(HttpMethod.Get, Play);

        // Assert — a play that passes the egress check ends at the missing plugin (500); a refused one is a 503.
        Assert.Equal(HttpStatusCode.OK, passed.Status);
        Assert.Equal(HttpStatusCode.InternalServerError, playHeld.Status);
        Assert.Equal(HttpStatusCode.OK, testHeld.Status);
        Assert.Equal(360, JsonDocument.Parse(testHeld.Body).RootElement.GetProperty("held").GetProperty("ageSeconds").GetInt32());
        Assert.Equal("held", Egress(statusHeld.Body).GetProperty("verdict").GetString());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, playExpired.Status);
        Assert.Equal(HttpStatusCode.BadGateway, testExpired.Status);
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, playChanged.Status);
        Assert.Contains(VpnEgressGuard.UnverifiedReason, playChanged.Body);
        Assert.Contains(VpnEgressGuard.SameAddressReason, playRefused.Body);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, playAfterRefusal.Status);
    }

    [Fact]
    public async Task ThroughTheHost_NotReadyAndReadyAgain_EndsThePass()
    {
        // Arrange
        var clock = new ManualClock { Now = DateTimeOffset.UtcNow };
        var probe = new ScriptedProbe();
        var connection = "ready-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, probe, clock: clock);
        await using var host = factory;
        using var tunnel = socket;
        var session = (VpnSession)factory.Services.GetService(typeof(VpnSession))!;
        var token = session.Status(includeToken: true).TunnelToken!;

        async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, object? body = null)
        {
            using var content = body is null ? null : System.Net.Http.Json.JsonContent.Create(body);
            using var request = RealHostVpnFixture.Request(method, path, connection, content);
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
            using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
            return response.StatusCode;
        }

        var passed = await SendAsync(HttpMethod.Post, "/vpn/self-test");
        probe.ExitDown = true;

        // Act
        await SendAsync(HttpMethod.Post, "/vpn/ready", new { ready = false });
        await SendAsync(HttpMethod.Post, "/vpn/ready", new { ready = true });
        var play = await SendAsync(HttpMethod.Get, "/play/https%3A%2F%2Fexample.test%2Fpage");

        // Assert
        Assert.Equal(HttpStatusCode.OK, passed);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play);
    }

    [Fact]
    public async Task TheRealHostsExitIdentity_NamesTheProfilesKeyAndEndpoint_AndEndsWithTheClaim()
    {
        // Arrange
        var probe = new ScriptedProbe();
        var connection = "rebind-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, probe);
        await using var host = factory;
        using var tunnel = socket;
        var session = (VpnSession)factory.Services.GetService(typeof(VpnSession))!;
        var before = session.ExitIdentity(connection);
        var status = session.Status(includeToken: true);

        // Act
        var disabled = session.TryDisable(takeover: false, status.TunnelToken, out _);
        var after = session.ExitIdentity(connection);

        // Assert
        Assert.True(disabled);
        Assert.NotNull(before);
        Assert.Null(after);
        Assert.NotNull(before.Tunnel);
        Assert.NotEmpty(before.ServerKey);
        Assert.Equal(RealHostVpnFixture.GenericEndpoint, before.Endpoint);
    }

    private static JsonElement Egress(string body) => JsonDocument.Parse(body).RootElement.GetProperty("egress");

    private static VpnSelfTestProbeResult NoAnswer(string why) => new(false, true, null, null, null, null, why);

    private static VpnEgressGuard Guard(IVpnSelfTestProbe probe, TimeProvider? clock = null) =>
        new(probe, NullLogger<VpnEgressGuard>.Instance, clock);

    private static HttpVpnSelfTestProbe ProbeFor(string site) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Vpn:SelfTestProbeUrl"] = site }).Build());

    private static async Task<(WebApplication App, string Base)> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return (app, app.Urls.First().TrimEnd('/'));
    }

    /// <summary>The real probe with one site for the host's own reads and one for reads through the exit, carried by the test.</summary>
    private sealed class SplitProbe(IVpnSelfTestProbe direct, IVpnSelfTestProbe exit, Uri tunnel) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            proxyUrl is null
                ? direct.ProbeAsync(null, mode, cancellationToken)
                : exit.ProbeAsync(tunnel, mode, cancellationToken);
    }

    private sealed class ScriptedProbe : IVpnSelfTestProbe
    {
        public bool ExitDown { get; set; }

        public bool Hang { get; set; }

        public bool HostHangs { get; set; }

        public bool HostNetworkUnknown { get; set; }

        public string? ExitNetwork { get; set; } = "AS64501";

        public TaskCompletionSource? ExitAsked { get; set; }

        public int ExitReads { get; private set; }

        public string Exit { get; set; } = ExitIp;

        public async Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                if (HostHangs)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                return new VpnSelfTestProbeResult(
                    true, false, HostIp, null, null, "Hostland", null, Asn: HostNetworkUnknown ? null : "AS64500", CountryIso: "HL");
            }

            ExitReads++;
            cancellationToken.ThrowIfCancellationRequested();
            ExitAsked?.TrySetResult();
            if (Hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return ExitDown
                ? NoAnswer("no answer")
                : new VpnSelfTestProbeResult(true, true, Exit, null, null, "Exitland", null, Asn: ExitNetwork, CountryIso: "XL");
        }
    }

    /// <summary>Passes until <see cref="Failure"/> names what goes wrong.</summary>
    private sealed class HoldProbe : IVpnSelfTestProbe
    {
        public string? Failure { get; set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                return Task.FromResult(Failure == "baseline"
                    ? NoAnswer("no answer")
                    : new VpnSelfTestProbeResult(true, false, HostIp, null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL"));
            }

            var pass = new VpnSelfTestProbeResult(true, true, ExitIp, null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL");
            var provider = mode == VpnEgressProbeMode.ProviderExitAssert;
            return Task.FromResult(Failure switch
            {
                "unanswered" => NoAnswer("no answer"),
                "provider-unanswered" => provider ? NoAnswer("no answer") : pass,
                "generic-unanswered" => provider ? pass : NoAnswer("no answer"),
                "other-address" => provider ? NoAnswer("no answer") : pass with { Ip = "203.0.113.77" },
                "not-public" => pass with { Ip = "10.0.0.9" },
                "host-address" => pass with { Ip = HostIp },
                "host-network" => pass with { Asn = "AS64500", CountryIso = "HL" },
                "not-a-provider-exit" => provider ? pass with { Ok = false } : pass,
                _ => pass,
            });
        }
    }

    /// <summary>The given probe for the host's read, a passing exit, and an other-family read that uses all of its time.</summary>
    private sealed class SlowFamilyProbe(IVpnSelfTestProbe host) : IVpnSelfTestProbe
    {
        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
            proxyUrl is null
                ? host.ProbeAsync(null, mode, cancellationToken)
                : Task.FromResult(new VpnSelfTestProbeResult(true, true, ExitIp, null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL"));

        public async Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken)
        {
            await Task.Delay(HttpVpnSelfTestProbe.FamilyProbeTimeout, cancellationToken);
            return NoAnswer("timed out");
        }
    }

    private sealed class GatedProbe : IVpnSelfTestProbe
    {
        private readonly TaskCompletionSource _providerAsked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                return new VpnSelfTestProbeResult(true, false, HostIp, null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL");
            }

            if (mode == VpnEgressProbeMode.ProviderExitAssert)
            {
                _providerAsked.TrySetResult();
            }
            else
            {
                await _providerAsked.Task.WaitAsync(cancellationToken);
            }

            return new VpnSelfTestProbeResult(true, true, ExitIp, null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A clock on which every wait is over at once and moves the time on by what was waited.</summary>
    private sealed class JumpingClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Elapsed.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Elapsed += dueTime;
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new IdleTimer();
        }
    }

    /// <summary>A clock whose timers fire only when the test says their time is up.</summary>
    private sealed class BudgetClock : TimeProvider
    {
        private readonly List<(TimeSpan Due, TimerCallback Callback, object? State)> _timers = [];
        private TimeSpan _elapsed;

        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;

        public override DateTimeOffset GetUtcNow() => Now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _elapsed.Ticks;

        public bool Has(TimeSpan due)
        {
            lock (_timers)
            {
                return _timers.Any(t => t.Due == due);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_timers)
            {
                _timers.Add((dueTime, callback, state));
            }

            return new IdleTimer();
        }

        public void Expire(TimeSpan due)
        {
            (TimeSpan Due, TimerCallback Callback, object? State)[] ready;
            lock (_timers)
            {
                ready = _timers.Where(t => t.Due == due).ToArray();
                _timers.RemoveAll(t => t.Due == due);
            }

            _elapsed += due;

            foreach (var timer in ready)
            {
                timer.Callback(timer.State);
            }
        }
    }

    private sealed class IdleTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
