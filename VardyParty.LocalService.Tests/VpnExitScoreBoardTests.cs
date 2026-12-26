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

    [Fact]
    public void AFullServer_DropsTheHostRecordedLongestAgo()
    {
        // Arrange
        var board = new VpnExitScoreBoard();
        const string Recent = "recent.example.test";
        board.RecordOpen(ServerB, Host, opened: true);
        board.RecordOpen(ServerB, Recent, opened: true);
        Fail(board, ServerA, VpnExitScoreBoard.BlockedAfterFailures);
        for (var i = 0; i < VpnExitScoreBoard.BlockedAfterFailures; i++)
        {
            board.RecordOpen(ServerA, Recent, opened: false);
        }

        // Act: one more new host than there is room for beside the two above.
        for (var i = 0; i < VpnExitScoreBoard.MaxHostsPerServer - 1; i++)
        {
            board.RecordOpen(ServerA, $"host{i}.example.test", opened: true);
        }

        // Assert
        Assert.Equal([Recent], board.Snapshot().Single(s => s.Server == ServerA).BlockedHosts);
    }

    [Fact]
    public void BlockedHosts_AreCapped_WithTheMostFailedKept()
    {
        // Arrange
        var board = new VpnExitScoreBoard();
        const string Worst = "zz.example.test";
        var hosts = Enumerable.Range(0, VpnExitScoreBoard.MaxBlockedHosts + 5).Select(i => $"host{i:D3}.example.test").Append(Worst).ToList();

        // Act
        foreach (var host in hosts)
        {
            board.RecordOpen(ServerB, host, opened: true);
            for (var i = 0; i < VpnExitScoreBoard.BlockedAfterFailures + (host == Worst ? 1 : 0); i++)
            {
                board.RecordOpen(ServerA, host, opened: false);
            }
        }

        // Assert
        var blocked = board.Snapshot().Single(s => s.Server == ServerA).BlockedHosts;
        Assert.Equal(VpnExitScoreBoard.MaxBlockedHosts, blocked.Count);
        Assert.Equal(Worst, blocked[0]);
    }
}
