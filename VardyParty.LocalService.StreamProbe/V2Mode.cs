using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Abstractions.Models;
using VardyParty.LocalService.V2.Scrape;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>--v2: the V2ScrapePlugin.StreamAsync that POST /v2 streams (system Chrome over CDP); one RESULT per chip.</summary>
internal static class V2Mode
{
    public static async Task RunAsync(
        ProbeOptions options, string? proxy, ILoggerFactory logFactory, List<ProbeResult> results, CancellationToken cancellationToken)
    {
        // Same switch POST /v2 sets from the VPN exit: Chrome and its playlist GETs go through this proxy.
        if (proxy is not null)
        {
            V2ScrapePlugin.ProxyServer.Value = proxy;
        }

        var plugin = new V2ScrapePlugin(new V2PlayEngine(new SystemChromeOptions(), NullLogger<V2PlayEngine>.Instance));
        using var health = new ClientHealth(proxy);

        foreach (var page in options.Pages)
        {
            ProbeConsole.Line($"=== {page} (proxy: {proxy ?? "none"})");
            var host = ProbeResult.HostOf(page);
            var request = new V2PlayRequest { PageUrl = page, Stream = options.Stream, StreamResults = true };
            var sawResult = false;
            var chips = 0;
            var withPlaylist = 0;
            var clock = Stopwatch.StartNew();
            try
            {
                await foreach (var ev in plugin.StreamAsync(request, cancellationToken))
                {
                    switch (ev.Type)
                    {
                        case V2PlayEvent.TypeChips:
                            ProbeConsole.Line($"  chips ({ev.Streams?.Count ?? 0}): {string.Join(", ", ev.Streams ?? [])}");
                            break;
                        case V2PlayEvent.TypeChip:
                            sawResult = true;
                            chips++;
                            withPlaylist += string.IsNullOrWhiteSpace(ev.Url) ? 0 : 1;
                            ProbeResult result;
                            try
                            {
                                result = await ProbeChipAsync(options, health, ev, host, proxy, cancellationToken);
                            }
                            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                result = new ProbeResult(host, ev.Label, "exception", "-", "-", false, ex.Message);
                            }

                            results.Add(result);
                            ProbeConsole.Result(result);
                            break;
                        case V2PlayEvent.TypeError:
                            ProbeConsole.Line($"  error {ev.StatusCode} reason={ev.Reason} {ev.Error}");
                            if (!sawResult)
                            {
                                sawResult = true;
                                var failed = new ProbeResult(host, null, (ev.StatusCode ?? 0).ToString(), "-", "-", false, ev.Error ?? ev.Reason);
                                results.Add(failed);
                                ProbeConsole.Result(failed);
                            }

                            break;
                        case V2PlayEvent.TypeDone:
                            ProbeConsole.Line("  done");
                            break;
                        default:
                            ProbeConsole.Line($"  {ev.Type}");
                            break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // One page that throws must not lose the results already printed, nor skip the pages after it.
                var failed = new ProbeResult(host, null, "exception", "-", "-", false, ex.Message);
                results.Add(failed);
                ProbeConsole.Result(failed);
            }

            clock.Stop();
            ProbeConsole.Line(Summarize(host, withPlaylist, clock.ElapsedMilliseconds).Format());
        }
    }

    /// <summary>
    /// V2 events carry no click or request-filter diagnostics (the V2 plugin reports chips and playlists only), so
    /// those fields are n/a here; the line still shows the elapsed time, whether a playlist came out and the packs.
    /// </summary>
    internal static RunSummary Summarize(string host, int chipsWithPlaylist, long elapsedMs) =>
        new("v2", host, null, null, null, null, [], null, elapsedMs,
            chipsWithPlaylist > 0, chipsWithPlaylist > 0 ? $"chips={chipsWithPlaylist}" : null,
            LoadedPlugins.Versions());

    private static async Task<ProbeResult> ProbeChipAsync(
        ProbeOptions options, ClientHealth health, V2PlayEvent ev, string host, string? proxy,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(ev.Url))
        {
            return new ProbeResult(host, ev.Label, "no-playlist", "-", "-", false, ev.Error);
        }

        ProbeConsole.Line($"  chip {ev.Label}: playlist {Redactor.Url(ev.Url)} rewritten={ev.RewrittenSegments?.Count ?? 0}");
        var status = await health.CheckAsync(ev.Url, ev.RequestHeaders, ev.RewrittenSegments, cancellationToken);
        ProbeConsole.Line($"  client-health {ev.Label}: {status}");
        var healthy = status == ClientHealth.Healthy;
        var playback = ProbeResult.NotRun;
        if (healthy && options.Ffmpeg is not null)
        {
            playback = await FfmpegPlayer.PlayAsync(options.Ffmpeg, ev.Url, ev.RequestHeaders, proxy, options.PlaySeconds, cancellationToken);
            ProbeConsole.Line($"  playback {ev.Label}: {playback}");
        }

        return new ProbeResult(
            host, ev.Label, "200", status, playback,
            ProbeResult.IsOk(healthy, options.Ffmpeg is not null, playback));
    }
}
