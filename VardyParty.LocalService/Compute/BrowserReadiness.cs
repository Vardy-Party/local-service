namespace VardyParty.LocalService.Compute;

/// <summary>Where the Playwright browsers stand: <c>/health</c> reports it and <c>/play</c> and <c>/v2</c> consult it.</summary>
public enum BrowserState
{
    /// <summary>Nothing to install (both builds present, or the startup install is switched off). Requests proceed.</summary>
    Ready,

    /// <summary>The first-run download is running in the background. <c>/play</c> and <c>/v2</c> answer a retryable 503.</summary>
    Installing,

    /// <summary>The install ended without a usable browser. Requests proceed (a system Chrome via CHROME may still work).</summary>
    Failed,
}

/// <summary>Thread-safe holder of <see cref="BrowserState"/>. Starts <see cref="BrowserState.Ready"/>.</summary>
public sealed class BrowserReadiness
{
    /// <summary>Seconds a client is told to wait before retrying while the browser installs.</summary>
    public const int RetryAfterSeconds = 30;

    private int _state = (int)BrowserState.Ready;

    public BrowserState State => (BrowserState)Volatile.Read(ref _state);

    /// <summary>True unless the install is still running; this is what <c>/health</c> calls <c>browserReady</c>.</summary>
    public bool IsReady => State != BrowserState.Installing;

    public void Set(BrowserState state) => Volatile.Write(ref _state, (int)state);
}
