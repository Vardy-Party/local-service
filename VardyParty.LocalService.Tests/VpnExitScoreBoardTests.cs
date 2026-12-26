using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Passive per-exit scoring (local-service #92, step 1).</summary>
public sealed class VpnExitScoreBoardTests
{
    private const string ServerA = "192.0.2.10:51820";
    private const string ServerB = "192.0.2.20:51820";
    private const string Host = "streams.example.test";

    private static void Fail(VpnExitScoreBoard board, string server, int times)
    {
        for (var i = 0; i < times; i++)
        {
            board.RecordOpen(server, Host, opened: false);
        }
    }

    // Unit
    [Fact]
    public void RecordResolve_CountsEachServerApart()
    {
        // Arrange
        var board = new VpnExitScoreBoard();

        // Act
        board.RecordResolve(ServerA, resolved: true);
        board.RecordResolve(ServerA, resolved: false);
        board.RecordResolve(ServerB, resolved: false);

        // Assert
        Assert.Collection(
            board.Snapshot(),
            a => Assert.Equal((ServerA, 2, 1), (a.Server, a.Resolves, a.Resolved)),
            b => Assert.Equal((ServerB, 1, 0), (b.Server, b.Resolves, b.Resolved)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RequestsThatUsedNoVpnServer_AreNotScored(string? server)
    {
        // Arrange
        var board = new VpnExitScoreBoard();

        // Act
        board.RecordResolve(server, resolved: true);
        board.RecordOpen(server, Host, opened: true);

        // Assert
        Assert.Empty(board.Snapshot());
    }

    // Business rules
    [Fact]
    public void AHostAnotherServerOpens_IsHeldAgainstTheServerThatNeverDoes()
    {
        // Arrange
        var board = new VpnExitScoreBoard();
        board.RecordOpen(ServerB, Host, opened: true);

        // Act
        Fail(board, ServerA, VpnExitScoreBoard.BlockedAfterFailures);

        // Assert
        Assert.Equal([Host], board.Snapshot().Single(s => s.Server == ServerA).BlockedHosts);
    }

    [Fact]
    public void AHostNoServerOpens_IsTheSitesFault()
    {
        // Arrange
        var board = new VpnExitScoreBoard();

        // Act
        Fail(board, ServerA, VpnExitScoreBoard.BlockedAfterFailures);
        Fail(board, ServerB, VpnExitScoreBoard.BlockedAfterFailures);

        // Assert
        Assert.All(board.Snapshot(), score => Assert.Empty(score.BlockedHosts));
    }

    [Theory]
    [InlineData(VpnExitScoreBoard.BlockedAfterFailures - 1, false)]
    [InlineData(VpnExitScoreBoard.BlockedAfterFailures, true)]
    public void AFewFailures_AreNoise(int failures, bool blocked)
    {
        // Arrange
        var board = new VpnExitScoreBoard();
        board.RecordOpen(ServerB, Host, opened: true);

        // Act
        Fail(board, ServerA, failures);

        // Assert
        Assert.Equal(blocked, board.Snapshot().Single(s => s.Server == ServerA).BlockedHosts.Count == 1);
    }

    [Fact]
    public void AHostTheServerHasOpenedOnce_IsNotBlocked()
    {
        // Arrange
        var board = new VpnExitScoreBoard();
        board.RecordOpen(ServerB, Host, opened: true);
        board.RecordOpen(ServerA, Host, opened: true);

        // Act
        Fail(board, ServerA, 10);

        // Assert
        Assert.All(board.Snapshot(), score => Assert.Empty(score.BlockedHosts));
    }
}
