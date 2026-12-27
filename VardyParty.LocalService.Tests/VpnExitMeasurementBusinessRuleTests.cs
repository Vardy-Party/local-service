using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>The rules a measurement must keep (local-service #92 and #94).</summary>
public sealed class VpnExitMeasurementBusinessRuleTests
{
    private static VpnRelay[] Spread(int count) =>
        [FictionalRelays.Current, .. Enumerable.Range(2, count).Select(n => FictionalRelays.Relay(n, $"C{(char)('A' + n)}", $"Town{n}", n, n))];

    [Fact]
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

    [Fact]
    public async Task AServerWhoseTunnelWillNotStart_ReadsNothing_AndTheOthersAreStillTried()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Failing.Add(FictionalRelays.Near.Hostname);
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal([0, 0, 8], harness.Measurement.Status!.Results.Select(result => result.Readable));
        Assert.Equal(FictionalRelays.Far.Hostname, harness.Measurement.Status.Recommendation!.Relay.Hostname);
    }

    [Fact]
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
    public async Task WithoutATunnelProgram_NothingIsMeasured()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Available = false;

        // Act
        var refusal = harness.Measurement.TryStart(harness.Connection, harness.Token);

        // Assert
        Assert.Equal(VpnMeasurementReasons.NoTunnelProgram, refusal);
    }
}
