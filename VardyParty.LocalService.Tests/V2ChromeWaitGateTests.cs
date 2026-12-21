using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class V2ChromeWaitGateTests
{
    [Fact]
    public void ForRequest_PopProxyUsesPhonePathWaitsIncludingWarm()
    {
        // Arrange
        var defaults = new ChromeLaunchDefaults
        {
            ChipWait = TimeSpan.FromSeconds(1),
            PlaylistWait = TimeSpan.FromSeconds(2),
            SegmentWait = TimeSpan.FromSeconds(3),
            WarmPlaylistWait = TimeSpan.FromSeconds(4),
            WarmSegmentWait = TimeSpan.FromSeconds(5)
        };

        // Act
        var options = V2ChromeWaitGate.ForRequest("http://127.0.0.1:9", defaults);

        // Assert
        Assert.NotNull(options);
        Assert.Equal(PhonePathBudget.ChipWait, options.ChipWait);
        Assert.Equal(PhonePathBudget.PlaylistWait, options.PlaylistWait);
        Assert.Equal(PhonePathBudget.SegmentWait, options.SegmentWait);
        Assert.Equal(PhonePathBudget.WarmPlaylistWait, options.WarmPlaylistWait);
        Assert.Equal(PhonePathBudget.WarmSegmentWait, options.WarmSegmentWait);
        Assert.Equal(defaults.Headless, options.Headless);
        Assert.Equal(defaults.MinRewrittenSamples, options.MinRewrittenSamples);
    }

    [Fact]
    public void ForRequest_WithoutPopProxyKeepsSingleton()
    {
        // Arrange
        var defaults = new ChromeLaunchDefaults
        {
            ChipWait = TimeSpan.FromSeconds(1),
            PlaylistWait = TimeSpan.FromSeconds(2),
            SegmentWait = TimeSpan.FromSeconds(3)
        };

        // Act
        var options = V2ChromeWaitGate.ForRequest(null, defaults);

        // Assert
        Assert.Null(options);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenGateIsFreeAndTokenCancelled_ThrowsAndKeepsPermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => V2ChromeWaitGate.EnterResolveAsync(gate, cts.Token));

        // Assert
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenCancelledWhileQueued_DoesNotReleaseTheHoldersPermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        using var held = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var queued = V2ChromeWaitGate.EnterResolveAsync(gate, cts.Token);

        // Act
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var countAfterCancel = gate.CurrentCount;
        held.Dispose();
        var countAfterHolderRelease = gate.CurrentCount;
        using var third = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var countWhileThirdHolds = gate.CurrentCount;
        third.Dispose();

        // Assert
        Assert.Equal(0, countAfterCancel);
        Assert.Equal(1, countAfterHolderRelease);
        Assert.Equal(0, countWhileThirdHolds);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenLeaseDisposedTwice_ReleasesExactlyOnce()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var first = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var secondTask = V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);

        // Act
        var secondWasQueued = !secondTask.IsCompleted;
        first.Dispose();
        first.Dispose();
        using var second = await secondTask;
        var countWhileSecondHolds = gate.CurrentCount;
        second.Dispose();

        // Assert
        Assert.True(secondWasQueued);
        Assert.Equal(0, countWhileSecondHolds);
        Assert.Equal(1, gate.CurrentCount);
    }
}
