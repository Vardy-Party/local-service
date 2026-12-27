using Microsoft.Extensions.DependencyInjection;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>The rules a measurement must keep (local-service #92 and #94).</summary>
public sealed class VpnExitMeasurementBusinessRuleTests
{
    private static VpnRelay[] Spread(int count) =>
        [FictionalRelays.Current, .. Enumerable.Range(2, count).Select(n => FictionalRelays.Relay(n, $"C{(char)('A' + n)}", $"Town{n}", n, n))];

    [Fact]
    [Trait("Protocol", "SRV-MSR-03")]
    public async Task TheServerTheExitReallyUses_GetsNoSecondTunnel_EvenWhenTheStoredProfileNamesAnother()
    {
        // Arrange: the exit device runs its own copy of the profile, on the far server.
        await using var harness = await VpnMeasurementHarness.StartAsync(exitHostname: FictionalRelays.Far.Hostname);

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(FictionalRelays.Far.Hostname, harness.Measurement.Status!.Current!.Hostname);
        Assert.DoesNotContain(harness.Tunnels.Started, relay => relay.Hostname == FictionalRelays.Far.Hostname);
        Assert.Contains(harness.Tunnels.Started, relay => relay.Hostname == FictionalRelays.Current.Hostname);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zz-nowhere-wg-001")]
    [Trait("Protocol", "SRV-MSR-03")]
    public async Task WhenTheLiveServerIsNotKnown_NoTunnelIsOpened(string exitHostname)
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync(exitHostname: exitHostname);

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(VpnMeasurementReasons.ServerUnknown, harness.Measurement.Status!.Reason);
        Assert.Equal(VpnMeasurementStates.Failed, harness.Measurement.Status.State);
        Assert.Empty(harness.Tunnels.Started);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-05")]
    public async Task TheRelayList_IsReadThroughTheExit()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();

        // Act
        await harness.MeasureAsync();

        // Assert: a loopback proxy of this service, not one of the measurement tunnels and not the direct network.
        Assert.StartsWith("http://127.0.0.1:", Assert.Single(harness.Relays.Proxies));
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-06")]
    public async Task ALinkThatResolvesButCannotBeRead_DoesNotCount()
    {
        // Arrange: every link resolves; the near server reads none of them.
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: 0);
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 3;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal([0, 0, 3], harness.Measurement.Status!.Results.Select(result => result.Readable));
    }

    [Fact]
    public async Task ACurrentServerThatIsNearlyAsGood_IsKept()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: 6);
        harness.Tunnels.Readable[FictionalRelays.Near.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        var advice = harness.Measurement.Status!.Recommendation!;
        Assert.False(advice.Change);
        Assert.Equal(FictionalRelays.Current.Hostname, advice.Relay.Hostname);
    }

    [Theory]
    [InlineData(2, 6)]
    [InlineData(1, 12)]
    [Trait("Protocol", "SRV-MSR-04")]
    public async Task TheSearchWidens_OnlyWhenEverythingDoesBadly(int bestReads, int serversTried)
    {
        // Arrange: eight links, so under two readable is under a quarter.
        var relays = Spread(14);
        await using var harness = await VpnMeasurementHarness.StartAsync(relays: relays);
        harness.Tunnels.Readable[relays[1].Hostname] = bestReads;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(VpnMeasurementStates.Done, harness.Measurement.Status!.State);
        Assert.Equal(serversTried, harness.Tunnels.Started.Count);
        Assert.Equal(1, harness.Tunnels.MostOpen);
    }

    [Theory]
    [InlineData("start-failed")]
    [InlineData("bad-peer")]
    [InlineData("busy")]
    [InlineData("something else")]
    [Trait("Protocol", "SRV-MSR-05")]
    public async Task AServerWhoseTunnelWillNotStart_IsNotMeasured_AndTheOthersAreStillTried(string reason)
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Failing[FictionalRelays.Near.Hostname] = reason;
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal([0, 0, 8], harness.Measurement.Status!.Results.Select(result => result.Readable));
        Assert.Equal([8, 0, 8], harness.Measurement.Status.Results.Select(result => result.Tried));
        Assert.Equal(FictionalRelays.Far.Hostname, harness.Measurement.Status.Recommendation!.Relay.Hostname);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(8)]
    public async Task WhenNoOtherServerCanBeMeasured_TheRunFails_WithoutAdvice_AndDoesNotWiden(int currentReads)
    {
        // Arrange: fourteen others, none of whose tunnels start.
        var relays = Spread(14);
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: currentReads, relays: relays);
        foreach (var relay in relays.Skip(1))
        {
            harness.Tunnels.Failing[relay.Hostname] = "start-failed";
        }

        // Act
        await harness.MeasureAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((VpnMeasurementStates.Failed, VpnMeasurementReasons.NoServerMeasured), (status.State, status.Reason));
        Assert.Null(status.Recommendation);
        Assert.Equal(VpnExitMeasurement.ServersPerRound, harness.Tunnels.Started.Count);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-01")]
    public async Task WhileSomethingIsBeingFound_NoMeasurementStarts()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        using var find = harness.Measurement.Playback();

        // Act
        var refusal = harness.Measurement.TryStart(harness.Connection, harness.Token);

        // Assert
        Assert.Equal(VpnMeasurementReasons.Playing, refusal);
        Assert.Empty(harness.Tunnels.Started);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-01")]
    public async Task AnExitThatDidNotDeclareIt_IsSentNothing()
    {
        // Arrange: an older Client, which would carry a tunnel's opens over the live one.
        await using var harness = await VpnMeasurementHarness.StartAsync(canMeasure: false);

        // Act
        var refusal = harness.Measurement.TryStart(harness.Connection, harness.Token);

        // Assert
        Assert.Equal(VpnMeasurementReasons.ExitCannotMeasure, refusal);
        Assert.Empty(harness.Exit.Frames);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-04")]
    public async Task TheExit_IsSentTheOtherServersKeyAndAddress_AndNothingFromTheProfile()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();

        // Act
        await harness.MeasureAsync();

        // Assert
        var asked = harness.Exit.Frames.Where(frame => frame.GetProperty("t").GetString() == "measure-open").ToArray();
        Assert.Equal(2, asked.Length);
        Assert.All(asked, frame => Assert.Equal(["t", "id", "publicKey", "endpoint"], frame.EnumerateObject().Select(field => field.Name)));
    }

    [Theory]
    [InlineData("playing", VpnMeasurementReasons.PlaybackStarted)]
    [InlineData("not-exit", VpnMeasurementReasons.ExitChanged)]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task AnExitThatIsPlaying_OrNoLongerTheExit_EndsTheRun(string answer, string reason)
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Failing[FictionalRelays.Near.Hostname] = answer;

        // Act
        await harness.MeasureAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((VpnMeasurementStates.Cancelled, reason), (status.State, status.Reason));
        Assert.Null(status.Recommendation);
        Assert.Equal([FictionalRelays.Near.Hostname], harness.Tunnels.Started.Select(relay => relay.Hostname));
    }

    [Theory]
    [InlineData("playing", VpnMeasurementReasons.PlaybackStarted)]
    [InlineData("claim-ended", VpnMeasurementReasons.ExitChanged)]
    [InlineData("live-changed", VpnMeasurementReasons.ExitChanged)]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task ATunnelTheExitCloses_ForPlaybackTheClaimOrTheLiveTunnel_EndsTheRun(string closed, string reason)
    {
        // Arrange: held while the first other server is being measured.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Resolvers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolvers.HoldFrom = 2;
        Assert.Null(harness.Measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await harness.Exit.CloseByExitAsync(closed);
        await harness.ResultAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((VpnMeasurementStates.Cancelled, reason), (status.State, status.Reason));
        Assert.Equal([FictionalRelays.Near.Hostname], harness.Tunnels.Started.Select(relay => relay.Hostname));
    }

    [Theory]
    [InlineData("playing", VpnMeasurementReasons.PlaybackStarted)]
    [InlineData("claim-ended", VpnMeasurementReasons.ExitChanged)]
    [InlineData("live-changed", VpnMeasurementReasons.ExitChanged)]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task ATunnelTheExitClosesWhileStarting_ForPlaybackTheClaimOrTheLiveTunnel_EndsTheRun(string closed, string reason)
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.ClosingWhileStarting[FictionalRelays.Near.Hostname] = closed;

        // Act
        await harness.MeasureAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((VpnMeasurementStates.Cancelled, reason), (status.State, status.Reason));
        Assert.Null(status.Recommendation);
        Assert.Equal([FictionalRelays.Near.Hostname], harness.Tunnels.Started.Select(relay => relay.Hostname));
    }

    [Theory]
    [InlineData("tunnel-exited")]
    [InlineData("time-limit")]
    [Trait("Protocol", "SRV-MSR-05")]
    public async Task ATunnelThatEndsByItself_GivesNothingMore_AndIsNeverReplacedByAnotherRoute(string closed)
    {
        // Arrange: it closes before any of its links has resolved.
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: 1);
        harness.Tunnels.Readable[FictionalRelays.Near.Hostname] = 8;
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolvers.Hold = hold;
        harness.Resolvers.HoldFrom = 2;
        Assert.Null(harness.Measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await harness.Exit.CloseByExitAsync(closed);
        // The closing has been read once the next frame sent after it is answered.
        await harness.WaitForClosedByExitAsync();
        hold.SetResult();
        await harness.ResultAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal(VpnMeasurementStates.Done, status.State);
        Assert.Equal([1, 0, 8], status.Results.Select(result => result.Readable));
        Assert.Single(harness.Exit.Requested, address => address.EndsWith("/link-0.m3u8", StringComparison.Ordinal));
        Assert.Equal(8, harness.Exit.Requested.Count);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task ACarrierThatDrops_EndsTheRun_WithoutWaitingForTheExit()
    {
        // Arrange: the exit never answers for the first other server.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Silent.Add(FictionalRelays.Near.Hostname);
        Assert.Null(harness.Measurement.TryStart(harness.Connection, harness.Token));
        await harness.WaitForMeasureOpenAsync();

        // Act
        await harness.Exit.DropAsync();
        await harness.Measurement.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((VpnMeasurementStates.Cancelled, VpnMeasurementReasons.ExitChanged), (status.State, status.Reason));
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task ACarrierThatReconnectsBetweenTwoClaimChecks_EndsTheRun()
    {
        // Arrange: held while the first other server is being measured, and the claim is not polled again.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Measurement.ClaimCheckInterval = TimeSpan.FromHours(1);
        harness.Resolvers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Resolvers.HoldFrom = 2;
        Assert.Null(harness.Measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act: the same connection id comes back on a new carrier.
        await using var again = await harness.ReconnectAsync();
        await harness.Measurement.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        var status = harness.Measurement.Status!;
        Assert.True(harness.Hub.IsConnected(harness.Connection));
        Assert.Equal((VpnMeasurementStates.Cancelled, VpnMeasurementReasons.ExitChanged), (status.State, status.Reason));
        Assert.Equal([FictionalRelays.Near.Hostname], harness.Tunnels.Started.Select(relay => relay.Hostname));
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-04")]
    public void TheSlowestServer_IsMeasured_BeforeTheExitsTunnelLimit()
    {
        // Arrange: MeasureTunnelMaxLife of the protocol, and every link of a full sample taking all its time.
        var exitLimit = TimeSpan.FromMinutes(6);
        var turns = (int)Math.Ceiling(VpnExitSamples.MaxSites / (double)VpnExitMeasurement.ResolvesAtOnce);

        // Act
        var slowest = turns * VpnExitMeasurement.ResolveTimeout;

        // Assert: with a minute to spare for starting and closing.
        Assert.True(slowest + TimeSpan.FromMinutes(1) <= exitLimit, $"one server may take {slowest}");
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-07")]
    public async Task ARecommendedChange_LeavesTheServerInUse_AndTheStoredProfile()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;
        var session = harness.Factory.Services.GetRequiredService<VpnSession>();
        session.ExitState(out var stored);

        // Act
        await harness.MeasureAsync();

        // Assert: the profile is as it was, and the live exit is still the one that answers.
        Assert.True(harness.Measurement.Status!.Recommendation!.Change);
        Assert.Equal(VpnExitState.Ready, session.ExitState(out var after));
        Assert.Equal(stored, after);
        Assert.True(session.TunnelTokenMatches(harness.Token));
        Assert.True(harness.Hub.IsConnected(harness.Connection));
        Assert.DoesNotContain(
            harness.Exit.Frames, frame => frame.GetProperty("t").GetString() is not ("measure-open" or "measure-close" or "open" or "close"));
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-04")]
    public async Task NothingIsKept_ForTheStreamsOfAClosedMeasurementTunnel()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();

        // Act
        await harness.MeasureAsync();

        // Assert
        var streams = harness.Exit.Frames.Where(frame => frame.TryGetProperty("tunnel", out _))
            .Select(frame => frame.GetProperty("id").GetInt32()).ToArray();
        Assert.NotEmpty(streams);
        Assert.All(streams, stream => Assert.False(harness.Hub.HoldsStream(harness.Connection, stream)));
    }

    [Fact]
    public async Task AnExitThatDoesNotAnswer_IsGivenALimitedTime_AndToldToClose()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Hub.MeasureAnswerTimeout = TimeSpan.FromSeconds(2);
        harness.Tunnels.Silent.Add(FictionalRelays.Near.Hostname);
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal([0, 0, 8], harness.Measurement.Status!.Results.Select(result => result.Readable));
        var frames = harness.Exit.Frames.Select(frame => (Kind: frame.GetProperty("t").GetString(), Id: frame.GetProperty("id").GetInt32())).ToArray();
        var unanswered = frames.First(frame => frame.Kind == "measure-open").Id;
        Assert.Contains(("measure-close", unanswered), frames);
    }
}
