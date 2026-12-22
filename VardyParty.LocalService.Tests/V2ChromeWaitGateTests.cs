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

    // Unit: the lease gives the permit back exactly once, and a wait that never succeeded gives back nothing
    [Fact]
    public async Task EnterResolveAsync_WhenAcquiredThenDisposed_TakesOnePermitAndReturnsIt()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);

        // Act
        var lease = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var countWhileHeld = gate.CurrentCount;
        lease.Dispose();

        // Assert
        Assert.Equal(0, countWhileHeld);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenLeaseDisposedTwice_ReleasesExactlyOnce()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var lease = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);

        // Act
        lease.Dispose();
        lease.Dispose();

        // Assert
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenGateIsFreeAndTokenAlreadyCancelled_ThrowsAndLeavesTheGateFree()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        // Act
        var wait = V2ChromeWaitGate.EnterResolveAsync(gate, cancelled.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_WhenCancelledWhileQueued_ThrowsAndNeverReleasesTheHoldersPermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        using var holder = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var queued = V2ChromeWaitGate.EnterResolveAsync(gate, cancel.Token);

        // Act
        await cancel.CancelAsync();

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.Equal(0, gate.CurrentCount);
    }

    [Fact]
    public async Task EnterResolveAsync_ForTheProductionGate_WhenAlreadyCancelled_ThrowsWithoutChangingOneResolve()
    {
        // Arrange
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var countBefore = V2ChromeWaitGate.OneResolve.CurrentCount;

        // Act
        var wait = V2ChromeWaitGate.EnterResolveAsync(cancelled.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.Equal(countBefore, V2ChromeWaitGate.OneResolve.CurrentCount);
    }
}
