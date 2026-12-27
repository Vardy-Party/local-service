using System.Net;

namespace VardyParty.LocalService.Compute;

/// <summary>Reads the provider's relay list through the proxy given: never directly.</summary>
public interface IVpnRelaySource
{
    Task<string> ReadAsync(string proxyUrl, CancellationToken cancellationToken);
}

internal sealed class HttpVpnRelaySource : IVpnRelaySource
{
    public async Task<string> ReadAsync(string proxyUrl, CancellationToken cancellationToken)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUrl) { BypassProxyOnLocal = false },
            AutomaticDecompression = DecompressionMethods.All
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 8 * 1024 * 1024 };
        return await http.GetStringAsync(VpnRelayList.Source, cancellationToken).ConfigureAwait(false);
    }
}

public static class VpnMeasurementStates
{
    public const string Running = "running";
    public const string Done = "done";
    public const string Cancelled = "cancelled";
    public const string Failed = "failed";
}

/// <summary>Why a measurement did not start, or did not finish.</summary>
public static class VpnMeasurementReasons
{
    // Refused at the start.
    public const string AlreadyRunning = "already-running";
    public const string Playing = "playing";
    public const string ExitNotReady = "exit-not-ready";
    public const string NotTheOwner = "not-the-exit-owner";
    public const string NoTunnelProgram = "no-tunnel-program";
    public const string NoScraper = "no-scraper";
    public const string BrowserInstalling = "browser-installing";
    public const string TooFewSamples = "too-few-recent-links";

    // Ended early.
    public const string PlaybackStarted = "playback-started";
    public const string StoppedByClient = "stopped";
    public const string ExitChanged = "exit-changed";
    public const string ServerUnknown = "current-server-unknown";
    public const string RelayListUnavailable = "relay-list-unavailable";
    public const string TimedOut = "timed-out";
    public const string Error = "error";
}

/// <summary>The latest measurement, running or finished.</summary>
public sealed record VpnMeasurementStatus(
    string State,
    string? Reason,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc,
    int Samples,
    VpnRelay? Current,
    IReadOnlyList<VpnExitResult> Results,
    VpnExitRecommendation? Recommendation);

/// <summary>
/// Active measurement (local-service #94, step 2): resolves recent links through the current server and about six near the viewer,
/// counts the playlists that can be read, and recommends a server. Nothing here changes the server in use.
/// <para>
/// Only the exit owner may start it, and by asking says that nothing is playing: LocalService cannot see playback itself. A
/// <c>/play</c> or <c>/v2</c> request stops it, as does the owner asking or the claim changing.
/// </para>
/// <para>
/// Traffic: the current server is measured through the live exit itself, never through a second tunnel to it, which could take
/// the live one's place on the server. Every other server is measured through a tunnel of its own, one at a time. The relay list
/// is read through the live exit. Nothing falls back to the direct network.
/// </para>
/// </summary>
public sealed class VpnExitMeasurement(
    IServiceProvider services,
    VpnSession session,
    VpnTunnelHub hub,
    VpnEgressGuard egress,
    VpnExitSamples samples,
    IVpnMeasurementTunnels tunnels,
    IVpnSampleResolvers resolvers,
    IVpnRelaySource relaySource,
    BrowserReadiness browser,
    IHostApplicationLifetime lifetime,
    ILogger<VpnExitMeasurement> logger,
    TimeProvider? time = null) : IAsyncDisposable
{
    /// <summary>How many servers beside the current one a round tries.</summary>
    public const int ServersPerRound = 6;

    /// <summary>With fewer links than this a count says too little to move anyone.</summary>
    public const int MinSamples = 4;

    public const int ResolvesAtOnce = 3;

    public static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(45);

    public static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(20);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private int _playing;
    private Run? _run;
    private VpnMeasurementStatus? _status;

    public VpnMeasurementStatus? Status
    {
        get
        {
            lock (_gate)
            {
                return _status;
            }
        }
    }

    /// <summary>The running measurement's task, for tests to wait on.</summary>
    internal Task Running
    {
        get
        {
            lock (_gate)
            {
                return _run?.Task ?? Task.CompletedTask;
            }
        }
    }

    /// <summary>Held by every stream request: it stops a running measurement, and none starts until it is released.</summary>
    public IDisposable Playback()
    {
        lock (_gate)
        {
            _playing++;
            StopUnlocked(VpnMeasurementReasons.PlaybackStarted);
        }

        return new Playing(this);
    }

    public void Stop()
    {
        lock (_gate)
        {
            StopUnlocked(VpnMeasurementReasons.StoppedByClient);
        }
    }

    /// <summary>The host is going: stop, and wait for the tunnel program to be closed.</summary>
    public async ValueTask DisposeAsync()
    {
        Stop();
        await Running.ConfigureAwait(false);
    }

    /// <summary>Starts a measurement and returns at once. Null when it started, else why it did not.</summary>
    public string? TryStart(string? connectionId, string? tunnelToken)
    {
        if (session.ExitState(out var server) != VpnExitState.Ready || connectionId is null || !hub.IsConnected(connectionId))
        {
            return VpnMeasurementReasons.ExitNotReady;
        }

        if (!session.TunnelTokenMatches(tunnelToken))
        {
            return VpnMeasurementReasons.NotTheOwner;
        }

        if (!tunnels.Available)
        {
            return VpnMeasurementReasons.NoTunnelProgram;
        }

        if (!resolvers.Available(services))
        {
            return VpnMeasurementReasons.NoScraper;
        }

        if (!browser.IsReady)
        {
            return VpnMeasurementReasons.BrowserInstalling;
        }

        var links = samples.Take();
        if (links.Count < MinSamples)
        {
            return VpnMeasurementReasons.TooFewSamples;
        }

        if (!session.TryReadConf(out var conf, out _))
        {
            return VpnMeasurementReasons.ExitNotReady;
        }

        lock (_gate)
        {
            if (_playing > 0)
            {
                return VpnMeasurementReasons.Playing;
            }

            if (_run is { Task.IsCompleted: false })
            {
                return VpnMeasurementReasons.AlreadyRunning;
            }

            var run = new Run(connectionId, tunnelToken!, server, conf!, links, CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping));
            _run = run;
            _status = new VpnMeasurementStatus(VpnMeasurementStates.Running, null, _time.GetUtcNow(), null, links.Count, null, [], null);
            run.Task = Task.Run(() => MeasureAsync(run));
        }

        return null;
    }

    private void StopUnlocked(string reason)
    {
        if (_run is { Task.IsCompleted: false, StoppedBecause: null } run)
        {
            run.StoppedBecause = reason;
            run.Cancel.Cancel();
        }
    }

    private async Task MeasureAsync(Run run)
    {
        run.Cancel.CancelAfter(RunTimeout);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(run.Cancel.Token);
        var watcher = WatchClaimAsync(run, watching.Token);
        try
        {
            logger.LogInformation("VPN exit measurement started with {Samples} recent links", run.Links.Count);
            var reason = await MeasureCoreAsync(run, run.Cancel.Token).ConfigureAwait(false);
            run.Cancel.Token.ThrowIfCancellationRequested();
            Finish(run, reason is null ? VpnMeasurementStates.Done : VpnMeasurementStates.Failed, reason);
        }
        catch (Exception) when (run.Cancel.IsCancellationRequested)
        {
            Finish(run, VpnMeasurementStates.Cancelled, run.StoppedBecause ?? VpnMeasurementReasons.TimedOut);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "VPN exit measurement failed");
            Finish(run, VpnMeasurementStates.Failed, VpnMeasurementReasons.Error);
        }
        finally
        {
            watching.Cancel();
            await watcher.ConfigureAwait(false);
            run.Cancel.Dispose();
        }
    }

    /// <summary>Null when a recommendation was made, else why not.</summary>
    private async Task<string?> MeasureCoreAsync(Run run, CancellationToken cancellationToken)
    {
        // The live exit, without a server name: what measuring opens is not part of the passive score.
        await using var live = hub.CreateProxy(run.ConnectionId);

        // Which server the live tunnel really uses, asked from the far end. The exit device runs its own saved copy of the profile,
        // so the stored one may name another server, and a second tunnel to the live server must never be opened.
        var check = await egress.EvaluateAsync(
            live.ProxyUrl, session.Status(includeToken: false).ExitDevice, VpnEgressProbeMode.ProviderExitAssert, cancellationToken).ConfigureAwait(false);
        if (!check.Verified || string.IsNullOrWhiteSpace(check.ExitHostname))
        {
            return VpnMeasurementReasons.ServerUnknown;
        }

        IReadOnlyList<VpnRelay> relays;
        try
        {
            relays = VpnRelayList.Parse(await relaySource.ReadAsync(live.ProxyUrl, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return VpnMeasurementReasons.RelayListUnavailable;
        }

        if (relays.Count == 0)
        {
            return VpnMeasurementReasons.RelayListUnavailable;
        }

        var current = relays.FirstOrDefault(relay => string.Equals(relay.Hostname, check.ExitHostname, StringComparison.OrdinalIgnoreCase));
        if (current is null)
        {
            return VpnMeasurementReasons.ServerUnknown;
        }

        Update(run, status => status with { Current = current });
        var anchor = VpnRelayList.Anchor(relays, egress.DirectCountryIso, current);
        var currentResult = await ScoreAsync(run, current, live.ProxyUrl, cancellationToken).ConfigureAwait(false);
        Add(run, currentResult);

        var tried = new List<VpnRelay> { current };
        var others = new List<VpnExitResult>();
        for (var round = 0; round < 2; round++)
        {
            foreach (var relay in VpnRelayList.Nearest(relays, anchor, tried, ServersPerRound))
            {
                tried.Add(relay);
                var result = await ScoreThroughOwnTunnelAsync(run, relay, cancellationToken).ConfigureAwait(false);
                others.Add(result);
                Add(run, result);
            }

            // Widen only when everything did badly: under a quarter of the links.
            var best = others.Select(other => other.Readable).Append(currentResult.Readable).Max();
            if (best * 4 >= run.Links.Count)
            {
                break;
            }
        }

        var recommendation = VpnExitRecommendation.Choose(currentResult, others);
        Update(run, status => status with { Recommendation = recommendation });
        logger.LogInformation(
            "VPN exit measurement recommends {Server} ({Reason}); current {Current} read {CurrentReadable} of {Samples}",
            recommendation.Relay.Hostname, recommendation.Reason, current.Hostname, currentResult.Readable, run.Links.Count);
        return null;
    }

    private async Task<VpnExitResult> ScoreThroughOwnTunnelAsync(Run run, VpnRelay relay, CancellationToken cancellationToken)
    {
        IVpnMeasurementTunnel tunnel;
        try
        {
            tunnel = await tunnels.StartAsync(run.Conf, relay, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The message only: it never holds the config.
            logger.LogWarning("VPN exit measurement could not start a tunnel to {Server}: {Error}", relay.Hostname, ex.Message);
            return new VpnExitResult(relay, 0, run.Links.Count);
        }

        await using (tunnel)
        {
            return await ScoreAsync(run, relay, tunnel.ProxyUrl, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<VpnExitResult> ScoreAsync(Run run, VpnRelay relay, string proxyUrl, CancellationToken cancellationToken)
    {
        var readable = 0;
        await using (var resolver = resolvers.Create(services))
        {
            await Parallel.ForEachAsync(
                run.Links,
                new ParallelOptions { MaxDegreeOfParallelism = ResolvesAtOnce, CancellationToken = cancellationToken },
                async (link, token) =>
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(ResolveTimeout);
                    try
                    {
                        var stream = await resolver.ResolveAsync(link, proxyUrl, limit.Token).ConfigureAwait(false);
                        if (stream is not null
                            && await VpnPlaylistProbe.IsReadableAsync(stream.Url, stream.Headers, proxyUrl, token).ConfigureAwait(false))
                        {
                            Interlocked.Increment(ref readable);
                        }
                    }
                    catch (Exception) when (!token.IsCancellationRequested)
                    {
                        // One link that throws or runs out of time is one link this server did not give.
                    }
                }).ConfigureAwait(false);
        }

        logger.LogInformation(
            "VPN exit measurement: {Server} read {Readable} of {Samples} playlists", relay.Hostname, readable, run.Links.Count);
        return new VpnExitResult(relay, readable, run.Links.Count);
    }

    /// <summary>Stops the run when the claim it was started for ends or changes: its tunnel key is then no longer ours to use.</summary>
    private async Task WatchClaimAsync(Run run, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
                if (session.ExitState(out var server) != VpnExitState.Ready
                    || !string.Equals(server, run.StoredServer, StringComparison.Ordinal)
                    || !session.TunnelTokenMatches(run.TunnelToken)
                    || !hub.IsConnected(run.ConnectionId))
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_run, run))
                        {
                            StopUnlocked(VpnMeasurementReasons.ExitChanged);
                        }
                    }

                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the run ended
        }
    }

    private void Add(Run run, VpnExitResult result) => Update(run, status => status with { Results = [.. status.Results, result] });

    private void Update(Run run, Func<VpnMeasurementStatus, VpnMeasurementStatus> change)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_run, run) && _status is { } status)
            {
                _status = change(status);
            }
        }
    }

    private void Finish(Run run, string state, string? reason)
    {
        Update(run, status => status with { State = state, Reason = reason, FinishedAtUtc = _time.GetUtcNow() });
        logger.LogInformation("VPN exit measurement ended: {State} {Reason}", state, reason ?? "");
    }

    private sealed class Run(
        string connectionId, string tunnelToken, string? storedServer, string conf, IReadOnlyList<VpnExitSample> links, CancellationTokenSource cancel)
    {
        public string ConnectionId { get; } = connectionId;
        public string TunnelToken { get; } = tunnelToken;
        public string? StoredServer { get; } = storedServer;
        public string Conf { get; } = conf;
        public IReadOnlyList<VpnExitSample> Links { get; } = links;
        public CancellationTokenSource Cancel { get; } = cancel;
        public string? StoppedBecause { get; set; }
        public Task Task { get; set; } = Task.CompletedTask;
    }

    private sealed class Playing(VpnExitMeasurement owner) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (!_released)
                {
                    _released = true;
                    owner._playing--;
                }
            }
        }
    }
}
