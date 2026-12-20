namespace VardyParty.LocalService.Compute;

/// <summary>Where the Playwright browsers stand: <c>/health</c> reports it and <c>/play</c> and <c>/v2</c> consult it.</summary>
public enum BrowserState
{
    /// <summary>Nothing to install (both builds present, or the startup install is switched off).</summary>
    Ready,

    /// <summary>A download is running in the background. <c>/play</c> and <c>/v2</c> answer a retryable 503.</summary>
    Installing,

    /// <summary>The last install attempt ended without a usable browser; a retry is scheduled. Requests proceed
    /// (a system Chrome via CHROME may still work) but <c>/health</c> says <c>browserReady=false</c>.</summary>
    Failed,
}

/// <summary>Thread-safe holder of <see cref="BrowserState"/>. Starts <see cref="BrowserState.Ready"/>.</summary>
public sealed class BrowserReadiness
{
    /// <summary>Seconds a client is told to wait before retrying while the browser installs.</summary>
    public const int RetryAfterSeconds = 30;

    private int _state = (int)BrowserState.Ready;

    public BrowserState State => (BrowserState)Volatile.Read(ref _state);

    /// <summary>True only when a browser is there: this is what <c>/health</c> calls <c>browserReady</c>.</summary>
    public bool IsReady => State == BrowserState.Ready;

    /// <summary>True while a download runs; the only state in which <c>/play</c> and <c>/v2</c> are refused.</summary>
    public bool IsInstalling => State == BrowserState.Installing;

    public void Set(BrowserState state) => Volatile.Write(ref _state, (int)state);
}
