namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class ProbeResultTests
{
    [Fact]
    public void Format_Page_IsOneRESULTLine()
    {
        // Arrange
        var result = new ProbeResult("streams.example", null, "200", "Healthy", "PLAYS 375 frames in 15s (h264 1280x720)", true);

        // Act
        var line = result.Format();

        // Assert
        Assert.Equal("RESULT streams.example resolve=200 health=Healthy playback=PLAYS 375 frames in 15s (h264 1280x720)", line);
    }

    [Fact]
    public void Format_Chip_NamesTheChipWithoutSpaces()
    {
        // Arrange
        var result = new ProbeResult("match.example", "Server 2 HD", "200", "Healthy", ProbeResult.NotRun, true);

        // Act
        var line = result.Format();

        // Assert
        Assert.Equal("RESULT match.example chip=Server2HD resolve=200 health=Healthy playback=not-run", line);
    }

    [Fact]
    public void Format_FailureNote_KeepsOnlyTheFirstLineAndIsRedacted()
    {
        // Arrange
        var result = new ProbeResult("streams.example", null, "502", "-", "-", false, "no stream https://cdn.example/token-abc123/x.m3u8?sig=zzz\nsecond line");

        // Act
        var line = result.Format();

        // Assert
        Assert.DoesNotContain("abc123", line);
        Assert.DoesNotContain("zzz", line);
        Assert.DoesNotContain("second line", line);
        Assert.EndsWith(")", line);
    }

    [Theory]
    [InlineData(true, false, "not-run", true)]
    [InlineData(true, true, "PLAYS 10 frames in 5s (video)", true)]
    [InlineData(true, true, "FAILS (ffmpeg timed out)", false)]
    [InlineData(true, true, "not-run", false)]
    [InlineData(false, false, "not-run", false)]
    [InlineData(false, true, "PLAYS 10 frames in 5s (video)", false)]
    public void IsOk_NeedsHealthAndPlaybackWhenRequested(bool healthy, bool playRequested, string playback, bool expected)
    {
        // Arrange / Act
        var ok = ProbeResult.IsOk(healthy, playRequested, playback);

        // Assert
        Assert.Equal(expected, ok);
    }

    [Fact]
    public void SummaryAndExitCode_CountOkResults()
    {
        // Arrange
        List<ProbeResult> results =
        [
            new("a.example", null, "200", "Healthy", "PLAYS 1 frames in 1s (video)", true),
            new("b.example", null, "200", "Healthy", "FAILS (x)", false),
            new("c.example", null, "502", "-", "-", false),
        ];

        // Act
        var summary = ProbeResult.Summary(results);
        var exit = ProbeResult.ExitCode(results);

        // Assert
        Assert.Equal("1/3 ok", summary);
        Assert.Equal(0, exit);
    }

    [Fact]
    public void ExitCode_NothingOk_IsNonZero()
    {
        // Arrange
        List<ProbeResult> results = [new("a.example", null, "502", "-", "-", false)];

        // Act
        var exit = ProbeResult.ExitCode(results);

        // Assert
        Assert.Equal(2, exit);
        Assert.Equal("0/1 ok", ProbeResult.Summary(results));
        Assert.Equal(2, ProbeResult.ExitCode([]));
    }
}
