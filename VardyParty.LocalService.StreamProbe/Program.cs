using Microsoft.Extensions.Logging;
using VardyParty.LocalService.StreamProbe;

// One in-process stream probe, no HTTP to LocalService, no auth.
//   --v1  page URLs -> V1ScrapePlugin (what GET /play runs) -> Client StreamHealthChecker -> optional ffmpeg playback
//   --v2  match page -> V2ScrapePlugin (what POST /v2 streams, system Chrome over CDP) -> chips -> health -> optional playback
// A RESULT line is printed (and flushed) as each page or chip finishes; the last line is "N/M ok".
// Exit 0 when at least one stream is ok (plays, with --play), 2 when none is, the arguments are wrong, the run
// fails outright or Ctrl+C stops it; the summary line is still printed for whatever finished.

var options = ProbeOptions.Parse(args);
var usageError = options.Error ?? options.ValidateFiles(File.Exists);
if (usageError is not null)
{
    Console.Error.WriteLine($"error: {usageError}");
    Console.Error.WriteLine(ProbeOptions.Usage);
    return 2;
}

// Ctrl+C cancels this token instead of killing the process, so the tunnel, ffmpeg and Chrome are disposed.
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var results = new List<ProbeResult>();
try
{
    using var logFactory = LoggerFactory.Create(b =>
        b.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning));

    using var tunnel = await ProbeTunnel.StartAsync(options, cts.Token);
    if (options.Mode == ProbeMode.V1)
    {
        await V1Mode.RunAsync(options, tunnel.Proxy, logFactory, results, cts.Token);
    }
    else
    {
        await V2Mode.RunAsync(options, tunnel.Proxy, logFactory, results, cts.Token);
    }
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    ProbeConsole.Line("cancelled");
    ProbeConsole.Line(ProbeResult.Summary(results));
    return 2;
}
catch (Exception ex)
{
    // Message only (no stack trace) and through the redactor like everything else the probe prints.
    ProbeConsole.Line($"error: {ex.GetType().Name}: {ex.Message}");
    ProbeConsole.Line(ProbeResult.Summary(results));
    return 2;
}

ProbeConsole.Line(ProbeResult.Summary(results));
return ProbeResult.ExitCode(results);
