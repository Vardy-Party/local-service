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
    public async Task CancelledQueuedResolveDoesNotReleaseGateHeldByAnotherRequest()
    {
        using var held = await V2ChromeWaitGate.EnterResolveAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => V2ChromeWaitGate.EnterResolveAsync(cts.Token));

        Assert.Equal(0, V2ChromeWaitGate.OneResolve.CurrentCount);
        held.Dispose();
        Assert.Equal(1, V2ChromeWaitGate.OneResolve.CurrentCount);
    }

    [Fact]
    public async Task ResolveLeasesSerializeAndReleaseExactlyOnce()
    {
        var first = await V2ChromeWaitGate.EnterResolveAsync(CancellationToken.None);
        var secondTask = V2ChromeWaitGate.EnterResolveAsync(CancellationToken.None);
        await Task.Delay(50);

        Assert.False(secondTask.IsCompleted);
        first.Dispose();
        first.Dispose();
        using var second = await secondTask;

        Assert.Equal(0, V2ChromeWaitGate.OneResolve.CurrentCount);
        second.Dispose();
        Assert.Equal(1, V2ChromeWaitGate.OneResolve.CurrentCount);
    }
}
