namespace VardyParty.LocalService.StreamProbe;

/// <summary>Real playback: decode a few seconds through the same proxy with the scrape's request headers.</summary>
internal static class FfmpegPlayer
{
    public static async Task<string> PlayAsync(string ffmpegPath, string url, Dictionary<string, string>? headers, string? proxy, int seconds, CancellationToken cancellationToken)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-hide_banner", "-nostats", "-loglevel", "info" })
        {
            psi.ArgumentList.Add(a);
        }

        if (proxy is not null)
        {
            psi.ArgumentList.Add("-http_proxy");
            psi.ArgumentList.Add(proxy);
        }

        var hdr = string.Concat((headers ?? []).Select(kv => $"{kv.Key}: {kv.Value}\r\n"));
        if (hdr.Length > 0)
        {
            psi.ArgumentList.Add("-headers");
            psi.ArgumentList.Add(hdr);
        }

        foreach (var a in new[] { "-t", seconds.ToString(), "-i", url, "-map", "0:v:0?", "-f", "null", "-progress", "pipe:1", "-" })
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds + 45));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // Timeout or Ctrl+C: either way the whole ffmpeg process tree goes, then Ctrl+C is passed on.
            proc.Kill(true);
            cancellationToken.ThrowIfCancellationRequested();
            return "FAILS (ffmpeg timed out)";
        }

        return PlaybackReport.Describe(await stdout, await stderr, seconds);
    }
}
