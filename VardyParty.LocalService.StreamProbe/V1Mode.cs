using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.V1.Scrape;
using VardyParty.LocalService.V1.Scrape.Models;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>--v1: the same V1ScrapePlugin.ResolveAsync that GET /play runs, then client health, then optional playback.</summary>
internal static class V1Mode
{
    public static async Task RunAsync(
        ProbeOptions options, string? proxy, ILoggerFactory logFactory, List<ProbeResult> results, CancellationToken cancellationToken)
    {
        var services = new ServiceCollection();
        services.AddSingleton(logFactory);
        services.AddLogging();
        services.AddV1ScrapePlugin(new PlaywrightOptions());
        await using var provider = services.BuildServiceProvider();
        var plugin = provider.GetRequiredService<V1ScrapePlugin>();
        using var health = new ClientHealth(proxy);

        foreach (var page in options.Pages)
        {
            ProbeConsole.Line($"=== {page} (proxy: {proxy ?? "none"})");
            var host = ProbeResult.HostOf(page);
            ProbeResult result;
            try
            {
                result = await ProbePageAsync(options, plugin, health, page, host, proxy, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result = new ProbeResult(host, null, "exception", "-", "-", false, ex.Message);
            }

            results.Add(result);
            ProbeConsole.Result(result);
        }
    }

    private static async Task<ProbeResult> ProbePageAsync(
        ProbeOptions options, V1ScrapePlugin plugin, ClientHealth health, string page, string host, string? proxy,
        CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var resolved = await plugin.ResolveAsync(
            page,
            new PlayRequestOptions { StreamName = options.Stream, ProxyServer = proxy },
            cancellationToken);
        clock.Stop();
        ProbeConsole.Line($"  resolve: status={resolved.StatusCode} url={Redactor.Url(resolved.Url)}");
        if (resolved.Error is not null)
        {
            ProbeConsole.Line($"  error: {resolved.Error}");
        }

        if (resolved.Diagnostics is { } d)
        {
            // Counts only: the diagnostics carry up to 100 raw network request URLs (and their tokens).
            ProbeConsole.Line(
                $"  diagnostics: requests={d.NetworkRequests.Count} responses={d.NetworkResponses.Count} " +
                $"failed={d.FailedRequests.Count} m3u8-decisions={d.M3u8Decisions.Count} frames={d.FrameUrls.Count} page-errors={d.PageErrors.Count}");
        }

        ProbeConsole.Line(Summarize(resolved, host, clock.ElapsedMilliseconds).Format());
        if (string.IsNullOrWhiteSpace(resolved.Url))
        {
            return new ProbeResult(host, null, resolved.StatusCode.ToString(), "-", "-", false, resolved.Error);
        }

        var status = await health.CheckAsync(resolved.Url, resolved.RequestHeaders, cancellationToken: cancellationToken);
        ProbeConsole.Line($"  client-health: {status}");
        var healthy = status == ClientHealth.Healthy;
        var playback = ProbeResult.NotRun;
        if (healthy && options.Ffmpeg is not null)
        {
            playback = await FfmpegPlayer.PlayAsync(options.Ffmpeg, resolved.Url, resolved.RequestHeaders, proxy, options.PlaySeconds, cancellationToken);
            ProbeConsole.Line($"  playback: {playback}");
        }

        return new ProbeResult(
            host, null, resolved.StatusCode.ToString(), status, playback,
            ProbeResult.IsOk(healthy, options.Ffmpeg is not null, playback));
    }

    /// <summary>
    /// Maps the plugin's own diagnostics onto the summary; only counts and host names leave this method.
    /// The request filter reports failures per host (<c>FailedRequestHosts</c>), not blocked/allowed counts.
    /// </summary>
    internal static RunSummary Summarize(PlayResult resolved, string host, long elapsedMs)
    {
        var d = resolved.Diagnostics;
        var clicks = d?.SelectorClicks;
        var accepted = d?.M3u8Decisions.FirstOrDefault(m => m.Accepted);
        var found = !string.IsNullOrWhiteSpace(resolved.Url);
        var how = accepted is null ? "network" : accepted.FromContentType ? "network-content-type" : "network-url";
        // The plugin's timings are milliseconds since the run started (Start itself is an epoch stamp): NavigationComplete is the page load.
        long? navigated = resolved.Timings is { NavigationComplete: > 0 } t ? t.NavigationComplete : null;
        return new RunSummary(
            "v1", host,
            d?.FrameUrls.Count,
            clicks?.Count(c => c.Clicked),
            clicks?.Count,
            d?.FailedRequests.Count,
            d?.FailedRequestHosts.Select(h => new HostFailures(h.Host, h.Failed, h.Pending)).ToList() ?? [],
            navigated,
            elapsedMs,
            found,
            found ? how : null,
            LoadedPlugins.Versions());
    }
}
