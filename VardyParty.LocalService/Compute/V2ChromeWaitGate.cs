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

    private sealed class ResolveLease(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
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
