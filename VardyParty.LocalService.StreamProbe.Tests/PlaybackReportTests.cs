namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class PlaybackReportTests
{
    [Fact]
    public void Describe_FramesDecoded_Plays()
    {
        // Arrange
        const string progress = "frame=100\nfps=25\nframe=375\nprogress=end";
        const string log = "Stream #0:0: Video: h264 (High), yuv420p, 1280x720, 25 fps";

        // Act
        var verdict = PlaybackReport.Describe(progress, log, 15);

        // Assert
        Assert.Equal("PLAYS 375 frames in 15s (h264 1280x720)", verdict);
    }

    [Fact]
    public void Describe_NoFrames_FailsWithRedactedLastLogLine()
    {
        // Arrange
        const string log = "opening\nServer returned 403 for https://cdn.example/token-abc/x.m3u8?sig=zzz\n";

        // Act
        var verdict = PlaybackReport.Describe("frame=0\n", log, 5);

        // Assert
        Assert.StartsWith("FAILS (no frames decoded:", verdict);
        Assert.DoesNotContain("abc", verdict);
        Assert.DoesNotContain("zzz", verdict);
    }

    [Fact]
    public void Describe_NoFrames_RedactsBeforeTruncatingSoACutSecretCannotSurvive()
    {
        // Arrange: the 100-character cut would fall inside the secret value if truncation came first.
        var log = "Server returned 403 for https://cdn.example/" + new string('p', 45) + "?a=1&access_token=S3CR3TS3CR3TS3CR3T";

        // Act
        var verdict = PlaybackReport.Describe("frame=0\n", log, 5);

        // Assert
        Assert.DoesNotContain("S3CR", verdict);
    }}
