using System.Text.RegularExpressions;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>Turns ffmpeg's -progress output and log into the one-line playback verdict.</summary>
public static partial class PlaybackReport
{
    [GeneratedRegex(@"frame=\s*(\d+)")]
    private static partial Regex FrameCount();

    [GeneratedRegex(@"Video: (\w+)[^\n]*?(\d{3,4}x\d{3,4})")]
    private static partial Regex VideoLine();

    public static string Describe(string progress, string log, int seconds)
    {
        var frames = FrameCount().Matches(progress).Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
        if (frames > 0)
        {
            var video = VideoLine().Match(log);
            return $"PLAYS {frames} frames in {seconds}s ({(video.Success ? video.Groups[1].Value + " " + video.Groups[2].Value : "video")})";
        }

        var last = Redactor.Redact(log.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "no output");
        return $"FAILS (no frames decoded: {last[..Math.Min(100, last.Length)]})";
    }
}
