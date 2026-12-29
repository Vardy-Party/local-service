namespace VardyParty.LocalService.Compute;

/// <summary>
/// Phone-path Chrome waits. The harvest plugin applies these on the request.
/// This gate only decides the wait values. It does not reference the plugin assembly.
/// </summary>
internal static class V2ChromeWaitGate
{
    internal static readonly SemaphoreSlim OneResolve = new(1, 1);

    /// <summary>
    /// Waits for the one-resolve gate and returns a lease that gives the permit back exactly once.
    /// A wait that is cancelled never takes a permit and returns no lease, so a caller that releases
    /// only through the lease cannot release a permit it does not hold.
    /// </summary>
    internal static Task<IDisposable> EnterResolveAsync(CancellationToken cancellationToken) =>
        EnterResolveAsync(OneResolve, cancellationToken);

    internal static async Task<IDisposable> EnterResolveAsync(SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new ResolveLease(gate);
    }

    /// <summary>
    /// The whole gated /v2 resolve in one place, called by Program.cs and by the tests: take the gate (the lease exists only after a
    /// successful wait), run <paramref name="body"/>, and on an exception let <see cref="RequestCancellation.End"/> answer a stop (503) or a
    /// vanished client (499, quiet) before <paramref name="onFailure"/> reports a real failure. The lease is returned and
    /// <paramref name="cleanup"/> runs on every path, success, failure, cancelled while queued, or cancelled after the gate was won.
    /// </summary>
    internal static Task<IResult> RunGatedAsync(
        SemaphoreSlim gate,
        HttpContext http,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken,
        ILogger logger,
        string correlationId,
        string remoteIp,
        Func<Task<IResult>> body,
        Func<Exception, Task<IResult>> onFailure,
        Func<ValueTask> cleanup) =>
        RunGatedAsync(
            gate, http, lifetime, cancellationToken, logger, correlationId, remoteIp,
            underGate => underGate(_ => body()),
            onFailure,
            cleanup);

    /// <summary>
    /// The same, for a route that has work to do BEFORE the gate (the plugin lookup and request scope): <paramref name="prepare"/> runs
    /// inside the guard without the permit and calls the delegate it is given to run the part that needs the permit. A throw in either
    /// part, or a wait cancelled while queued, is answered like any other failure and the proxy is still closed.
    /// </summary>
    internal static async Task<IResult> RunGatedAsync(
        SemaphoreSlim gate,
        HttpContext http,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken,
        ILogger logger,
        string correlationId,
        string remoteIp,
        Func<Func<Func<IResolveLease, Task<IResult>>, Task<IResult>>, Task<IResult>> prepare,
        Func<Exception, Task<IResult>> onFailure,
        Func<ValueTask> cleanup,
        CancellationToken? queueToken = null,
        Func<Task<IDisposable>, Task<IDisposable>>? whileQueued = null)
    {
        return await RouteGuard.RunAsync(
            "/v2", http, lifetime, cancellationToken, logger, correlationId, remoteIp,
            () => prepare(async underGate =>
            {
                var entering = EnterResolveAsync(gate, queueToken ?? cancellationToken);
                IDisposable entered;
                try
                {
                    entered = await (whileQueued is null ? entering : whileQueued(entering)).ConfigureAwait(false);
                }
                catch
                {
                    // A permit won after the wait was given up on (a progress write that failed) goes straight back.
                    _ = entering.ContinueWith(
                        static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    throw;
                }

                using var lease = (IResolveLease)entered;
                return await underGate(lease).ConfigureAwait(false);
            }),
            onFailure,
            cleanup).ConfigureAwait(false);
    }

    private sealed class ResolveLease(SemaphoreSlim gate) : IResolveLease
    {
        private int _disposed;
        private Task? _holdUntil;

        public void HoldUntil(Task work) => _holdUntil = work;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_holdUntil is { IsCompleted: false } work)
            {
                _ = work.ContinueWith(
                    _ => gate.Release(),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else
            {
                gate.Release();
            }
        }
    }

    public static ChromeLaunchDefaults? ForRequest(string? popProxy, ChromeLaunchDefaults defaults)
    {
        if (popProxy is null)
        {
            return null;
        }

        return new ChromeLaunchDefaults
        {
            Headless = defaults.Headless,
            ExecutablePath = defaults.ExecutablePath,
            CdpReadyTimeout = defaults.CdpReadyTimeout,
            ChipWait = PhonePathBudget.ChipWait,
            PlaylistWait = PhonePathBudget.PlaylistWait,
            SegmentWait = PhonePathBudget.SegmentWait,
            WarmPlaylistWait = PhonePathBudget.WarmPlaylistWait,
            WarmSegmentWait = PhonePathBudget.WarmSegmentWait,
            MinRewrittenSamples = defaults.MinRewrittenSamples,
            DumpScriptBodiesDir = defaults.DumpScriptBodiesDir,
            ProxyServer = defaults.ProxyServer
        };
    }
}

/// <summary>The one-resolve permit. Disposing gives it back, once <see cref="HoldUntil"/>'s work has ended if one was set.</summary>
internal interface IResolveLease : IDisposable
{
    void HoldUntil(Task work);
}

internal sealed class ChromeLaunchDefaults
{
    public bool Headless { get; init; } = true;
    public string? ExecutablePath { get; init; }
    public TimeSpan CdpReadyTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan ChipWait { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan PlaylistWait { get; init; } = TimeSpan.FromSeconds(25);
    public TimeSpan SegmentWait { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan WarmPlaylistWait { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan WarmSegmentWait { get; init; } = TimeSpan.FromSeconds(10);
    public int MinRewrittenSamples { get; init; } = 3;
    public string? DumpScriptBodiesDir { get; init; }
    public string? ProxyServer { get; init; }
}
