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
    public const string ExitCannotMeasure = "exit-cannot-measure";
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
    public const string NoServerMeasured = "no-server-measured";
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
/// the live one's place on the server. Every other server is measured through a tunnel the exit device runs for it, one at a
/// time (<see cref="VpnMeasurementTunnel"/>). The relay list is read through the live exit. Nothing falls back to the live tunnel
/// or the direct network. Another server's traffic passes the same <see cref="PopConnectProxy"/> rules as the live exit's, and
/// the exit is asked again which server is live before each tunnel.
/// </para>
/// </summary>
public sealed class VpnExitMeasurement(
    IServiceProvider services,
    VpnSession session,
    VpnTunnelHub hub,
    VpnEgressGuard egress,
    VpnExitSamples samples,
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

    /// <summary>What the exit device is known to bear: the Client runs no more than two plays at once on LocalService.</summary>
    public const int ResolvesAtOnce = 2;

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

    /// <summary>How long one run may take. A test shortens it.</summary>
    internal TimeSpan TimeLimit { get; set; } = RunTimeout;

    /// <summary>How often a run looks at the claim. A lost carrier does not wait for it. A test lengthens it.</summary>
    internal TimeSpan ClaimCheckInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Called once an ended run's cancellation source is disposed, for a test to act inside that window.</summary>
    internal Action? RunReleased { get; set; }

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

        if (!hub.CanMeasure(connectionId))
        {
            return VpnMeasurementReasons.ExitCannotMeasure;
        }

        if (!resolvers.Available(services))
        {
            return VpnMeasurementReasons.NoScraper;
        }

        if (!browser.IsReady)
        {
            return VpnMeasurementReasons.BrowserInstalling;
        }

        // This carrier, not this connection id: a reconnect is a new one, and the exit closed its tunnel with the old one.
        var carrierLost = hub.CarrierLost(connectionId);
        var links = samples.Take();
        if (links.Count < MinSamples)
        {
            return VpnMeasurementReasons.TooFewSamples;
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

            var run = new Run(connectionId, carrierLost, tunnelToken!, server, links, CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping));
            _run = run;
            _status = new VpnMeasurementStatus(VpnMeasurementStates.Running, null, _time.GetUtcNow(), null, links.Count, null, [], null);
            run.Task = Task.Run(() => MeasureAsync(run));
        }

        return null;
    }

    /// <summary>
    /// Cancels without running any of the run's callbacks on this thread: a stream request calls this under the lock and must not
    /// wait for a tunnel to close. A retired run's cancellation source may already be disposed, so it is left alone.
    /// </summary>
    private void StopUnlocked(string reason)
    {
        if (_run is { Retired: false, Task.IsCompleted: false, StoppedBecause: null } run)
        {
            run.StoppedBecause = reason;
            run.Cancelling = run.Cancel.CancelAsync();
        }
    }

    private async Task MeasureAsync(Run run)
    {
        run.Cancel.CancelAfter(TimeLimit);
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(run.Cancel.Token);
        var watcher = WatchClaimAsync(run, watching.Token);
        try
        {
            using var carrier = run.CarrierLost.Register(() => Stop(run, VpnMeasurementReasons.ExitChanged));
            logger.LogInformation("VPN exit measurement started with {Samples} recent links", run.Links.Count);
            var reason = await MeasureCoreAsync(run, run.Cancel.Token).ConfigureAwait(false);
            run.Cancel.Token.ThrowIfCancellationRequested();
            Finish(run, reason is null ? VpnMeasurementStates.Done : VpnMeasurementStates.Failed, reason);
        }
        catch (Exception) when (run.Cancel.IsCancellationRequested)
        {
            // Out of time is not a stop: what was finished still says something.
            if (run.StoppedBecause is null && !lifetime.ApplicationStopping.IsCancellationRequested && RecommendFromFinished(run))
            {
                Finish(run, VpnMeasurementStates.Done, VpnMeasurementReasons.TimedOut);
            }
            else
            {
                Finish(run, VpnMeasurementStates.Cancelled, run.StoppedBecause ?? VpnMeasurementReasons.TimedOut);
            }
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
            Task cancelling;
            lock (_gate)
            {
                run.Retired = true;
                cancelling = run.Cancelling;
            }

            await cancelling.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            run.Cancel.Dispose();
            RunReleased?.Invoke();
        }
    }

    /// <summary>Null when a recommendation was made, else why not.</summary>
    private async Task<string?> MeasureCoreAsync(Run run, CancellationToken cancellationToken)
    {
        // The live exit, without a server name: what measuring opens is not part of the passive score.
        await using var live = hub.CreateProxy(run.ConnectionId);

        // Which server the live tunnel really uses, asked from the far end. The exit device runs its own saved copy of the profile,
        // so the stored one may name another server, and a second tunnel to the live server must never be opened.
        var liveHostname = await LiveServerAsync(live.ProxyUrl, cancellationToken).ConfigureAwait(false);
        if (liveHostname is null)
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

        var current = relays.FirstOrDefault(relay => string.Equals(relay.Hostname, liveHostname, StringComparison.OrdinalIgnoreCase));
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

                // The exit device may have reconnected elsewhere since the last look, perhaps to this very server.
                var stillLive = await LiveServerAsync(live.ProxyUrl, cancellationToken).ConfigureAwait(false);
                if (stillLive is null)
                {
                    return VpnMeasurementReasons.ServerUnknown;
                }

                if (!string.Equals(stillLive, liveHostname, StringComparison.OrdinalIgnoreCase))
                {
                    Stop(run, VpnMeasurementReasons.ExitChanged);
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var result = await ScoreThroughOwnTunnelAsync(run, relay, cancellationToken).ConfigureAwait(false);
                others.Add(result);
                Add(run, result);
            }

            // No tunnel started for any of them: more of the same would not start either.
            if (others.TrueForAll(other => other.Tried == 0))
            {
                break;
            }

            // Widen only when everything did badly: under a quarter of the links.
            var best = others.Select(other => other.Readable).Append(currentResult.Readable).Max();
            if (best * 4 >= run.Links.Count)
            {
                break;
            }
        }

        // Nothing was compared, so there is no advice to give.
        if (others.Count > 0 && others.TrueForAll(other => other.Tried == 0))
        {
            return VpnMeasurementReasons.NoServerMeasured;
        }

        Recommend(run, currentResult, others);
        return null;
    }

    /// <summary>The server the live exit leaves from, as its far end names it; null when that cannot be proven.</summary>
    private async Task<string?> LiveServerAsync(string liveProxyUrl, CancellationToken cancellationToken)
    {
        var check = await egress.EvaluateAsync(
            liveProxyUrl, session.Status(includeToken: false).ExitDevice, VpnEgressProbeMode.ProviderExitAssert, cancellationToken).ConfigureAwait(false);
        return check.Verified && !string.IsNullOrWhiteSpace(check.ExitHostname) ? check.ExitHostname : null;
    }

    /// <summary>Recommends from the servers already scored. False with fewer than the current one and one other: nothing to compare.</summary>
    private bool RecommendFromFinished(Run run)
    {
        var results = Status?.Results ?? [];
        if (!results.Skip(1).Any(other => other.Tried > 0))
        {
            return false;
        }

        Recommend(run, results[0], results.Skip(1).ToList());
        return true;
    }

    private void Recommend(Run run, VpnExitResult current, IReadOnlyList<VpnExitResult> others)
    {
        var recommendation = VpnExitRecommendation.Choose(current, others);
        Update(run, status => status with { Recommendation = recommendation });
        logger.LogInformation(
            "VPN exit measurement recommends {Server} ({Reason}); current {Current} read {CurrentReadable} of {Samples}",
            recommendation.Relay.Hostname, recommendation.Reason, current.Relay.Hostname, current.Readable, run.Links.Count);
    }

    private async Task<VpnExitResult> ScoreThroughOwnTunnelAsync(Run run, VpnRelay relay, CancellationToken cancellationToken)
    {
        VpnMeasurementTunnel tunnel;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            tunnel = await hub.OpenMeasurementTunnelAsync(run.ConnectionId, relay, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Playing, or no longer the exit, is not this server's fault and ends the run; so does a lost carrier.
            StopFor(run, (ex as VpnMeasurementRefusedException)?.Reason);
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("VPN exit measurement could not start a tunnel to {Server}: {Error}", relay.Hostname, ex.Message);
            return new VpnExitResult(relay, 0, 0);
        }

        await using (tunnel.ConfigureAwait(false))
        {
            // The exit may close it on its own: playback or the claim ending stops the run at once.
            _ = tunnel.ClosedByExit.ContinueWith(
                closed => StopFor(run, closed.Result), CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            var result = await ScoreAsync(run, relay, tunnel.ProxyUrl, cancellationToken).ConfigureAwait(false);
            if (tunnel.ClosedByExit.IsCompletedSuccessfully)
            {
                StopFor(run, tunnel.ClosedByExit.Result);
            }

            StopFor(run, null);
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
    }

    /// <summary>Stops the run for what the exit said about a measurement tunnel, or for a carrier that has gone.</summary>
    private void StopFor(Run run, string? exitReason)
    {
        var reason = exitReason switch
        {
            VpnMeasureLink.Playing => VpnMeasurementReasons.PlaybackStarted,
            VpnMeasureLink.ClaimEnded or VpnMeasureLink.LiveChanged or VpnMeasureLink.NotExit => VpnMeasurementReasons.ExitChanged,
            _ => !run.CarrierLost.IsCancellationRequested && hub.IsConnected(run.ConnectionId) ? null : VpnMeasurementReasons.ExitChanged
        };
        if (reason is not null)
        {
            Stop(run, reason);
        }
    }

    /// <summary>Stops <paramref name="run"/>, and only it, for <paramref name="reason"/>.</summary>
    private void Stop(Run run, string reason)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_run, run))
            {
                StopUnlocked(reason);
            }
        }
    }

    /// <summary>A resolver that will not close is one server's fault: it is logged and the run goes on.</summary>
    private async Task CloseAsync(IAsyncDisposable measured, VpnRelay relay)
    {
        try
        {
            await measured.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning("VPN exit measurement could not close what it used for {Server}: {Error}", relay.Hostname, ex.Message);
        }
    }

    private async Task<VpnExitResult> ScoreAsync(Run run, VpnRelay relay, string proxyUrl, CancellationToken cancellationToken)
    {
        var readable = 0;
        var resolver = resolvers.Create(services);
        try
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
                            && await VpnPlaylistProbe.IsReadableAsync(stream.Url, stream.Headers, proxyUrl, limit.Token).ConfigureAwait(false))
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
        finally
        {
            await CloseAsync(resolver, relay).ConfigureAwait(false);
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
                await Task.Delay(ClaimCheckInterval, cancellationToken).ConfigureAwait(false);
                if (session.ExitState(out var server) != VpnExitState.Ready
                    || !string.Equals(server, run.StoredServer, StringComparison.Ordinal)
                    || !session.TunnelTokenMatches(run.TunnelToken)
                    || !hub.IsConnected(run.ConnectionId))
                {
                    Stop(run, VpnMeasurementReasons.ExitChanged);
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
        string connectionId, CancellationToken carrierLost, string tunnelToken, string? storedServer, IReadOnlyList<VpnExitSample> links, CancellationTokenSource cancel)
    {
        public string ConnectionId { get; } = connectionId;
        public CancellationToken CarrierLost { get; } = carrierLost;
        public string TunnelToken { get; } = tunnelToken;
        public string? StoredServer { get; } = storedServer;
        public IReadOnlyList<VpnExitSample> Links { get; } = links;
        public CancellationTokenSource Cancel { get; } = cancel;
        public string? StoppedBecause { get; set; }
        public Task Cancelling { get; set; } = Task.CompletedTask;
        /// <summary>Set before <see cref="Cancel"/> is disposed: nothing may cancel it after that.</summary>
        public bool Retired { get; set; }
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
