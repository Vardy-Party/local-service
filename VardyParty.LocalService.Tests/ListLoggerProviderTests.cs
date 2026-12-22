using Microsoft.Extensions.Logging;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>The test log's wait helper, which several tests use as a completion signal instead of polling.</summary>
public sealed class ListLoggerProviderTests
{
    [Fact]
    public async Task AWaiterRegisteredBeforeTheLineIsLogged_CompletesWhenItIsLogged()
    {
        // Arrange
        var provider = new ListLoggerProvider();
        var logger = provider.CreateLogger("t");
        var waiting = provider.WaitForLineAsync(l => l.Message.Contains("client went away", StringComparison.Ordinal));
        var completedEarly = waiting.IsCompleted;

        // Act
        logger.LogDebug("[c1] /play for 203.0.113.9 ended because the client went away");
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.False(completedEarly);
        Assert.True(waiting.IsCompletedSuccessfully);
    }

    [Fact]
    public void ALineThatWasAlreadyLogged_CompletesTheWaiterImmediately()
    {
        // Arrange
        var provider = new ListLoggerProvider();
        provider.CreateLogger("t").LogWarning("already here");

        // Act
        var waiting = provider.WaitForLineAsync(l => l.Level == LogLevel.Warning);

        // Assert
        Assert.True(waiting.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task ANonMatchingLine_DoesNotCompleteTheWaiter_ButALaterMatchingOneDoes()
    {
        // Arrange
        var provider = new ListLoggerProvider();
        var logger = provider.CreateLogger("t");
        var waiting = provider.WaitForLineAsync(l => l.Message == "wanted");

        // Act
        logger.LogInformation("something else");
        var completedByOther = waiting.IsCompleted;
        logger.LogInformation("wanted");
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.False(completedByOther);
        Assert.True(waiting.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task AWaiterForALineThatIsNeverLogged_TimesOutOnTheCallersWait()
    {
        // Arrange
        var provider = new ListLoggerProvider();
        provider.CreateLogger("t").LogInformation("unrelated");
        var waiting = provider.WaitForLineAsync(l => l.Message == "never");

        // Act
        var wait = () => waiting.WaitAsync(TimeSpan.FromMilliseconds(50));

        // Assert
        await Assert.ThrowsAsync<TimeoutException>(wait);
    }

    [Fact]
    public async Task ManyWaitersAndManyLoggingThreads_NeverLoseACompletion()
    {
        // Arrange
        var provider = new ListLoggerProvider();
        var logger = provider.CreateLogger("t");
        var waiters = Enumerable.Range(0, 200).Select(i => provider.WaitForLineAsync(l => l.Message == "line-" + i)).ToList();

        // Act
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() => logger.LogInformation("line-" + i))));
        await Task.WhenAll(waiters).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.All(waiters, w => Assert.True(w.IsCompletedSuccessfully));
    }
}
