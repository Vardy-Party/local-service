namespace VardyParty.LocalService.Compute;

/// <summary>The exit answered <c>measure-failed</c>, so no measurement tunnel was started.</summary>
internal sealed class VpnMeasurementRefusedException(string reason)
    : IOException($"the exit did not start a measurement tunnel: {reason}")
{
    public string Reason { get; } = reason;
}

/// <summary>What the exit has said about one measurement tunnel it was asked for.</summary>
internal sealed class VpnMeasureLink
{
    public const string Busy = "busy";
    public const string Playing = "playing";
    public const string BadPeer = "bad-peer";
    public const string StartFailed = "start-failed";
    public const string NotExit = "not-exit";

    public const string Requested = "requested";
    public const string TimeLimit = "time-limit";
    public const string ClaimEnded = "claim-ended";
    public const string LiveChanged = "live-changed";
    public const string TunnelExited = "tunnel-exited";

    private const string Unknown = "unknown";

    private int _open;

    /// <summary>Null once it is open, else why it is not.</summary>
    public TaskCompletionSource<string?> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Why the exit closed it.</summary>
    public TaskCompletionSource<string> Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool IsOpen => Volatile.Read(ref _open) == 1 && !Closed.Task.IsCompleted;

    public void Opened()
    {
        Volatile.Write(ref _open, 1);
        Answer.TrySetResult(null);
    }

    public void Failed(string reason) => Answer.TrySetResult(reason);

    public void ClosedByExit(string reason)
    {
        // Still starting: what ends a run must reach it. Anything else is a tunnel that did not start.
        Answer.TrySetResult(reason is Playing or ClaimEnded or LiveChanged ? reason : StartFailed);
        Closed.TrySetResult(reason);
    }

    /// <summary>The carrier went: whatever is waiting on this tunnel fails.</summary>
    public void Lost()
    {
        Volatile.Write(ref _open, 0);
        Answer.TrySetException(new IOException("vpn exit is offline"));
        // Observed here: nothing may be waiting any more.
        _ = Answer.Task.Exception;
        Closed.TrySetCanceled();
    }

    // Only the protocol's words are kept: what the exit sent is never repeated in a log as it came.
    public static string FailureReason(string? sent) => sent is Busy or Playing or BadPeer or StartFailed or NotExit ? sent : Unknown;

    public static string ClosedReason(string? sent) =>
        sent is Requested or Playing or TimeLimit or ClaimEnded or LiveChanged or TunnelExited ? sent : Unknown;
}

/// <summary>
/// A tunnel to one server that the exit device runs for measuring, as a loopback proxy here (protocol section 8). It goes through
/// the same <see cref="PopConnectProxy"/> rules as the live exit, so every server is measured under the same host and port rules,
/// and every host is opened through the tunnel: never through the live one or the direct network.
/// </summary>
internal sealed class VpnMeasurementTunnel : IAsyncDisposable
{
    /// <summary>The <c>/vpn/tunnel</c> header a carrier declares its features in.</summary>
    public const string FeaturesHeader = "X-Vardy-Carrier-Features";

    public const string MeasureFeature = "measure";

    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    private readonly VpnClientTunnel _carrier;
    private readonly int _id;
    private readonly TimeSpan _closeWait;
    private readonly PopConnectProxy _proxy;

    private VpnMeasurementTunnel(VpnClientTunnel carrier, int id, VpnMeasureLink link, TimeSpan closeWait)
    {
        _carrier = carrier;
        _id = id;
        _closeWait = closeWait;
        ClosedByExit = link.Closed.Task;
        _proxy = new PopConnectProxy(Open, Open);
    }

    public static async Task<VpnMeasurementTunnel> OpenAsync(
        VpnClientTunnel carrier, VpnRelay relay, TimeSpan answerWait, TimeSpan closeWait, CancellationToken cancellationToken)
    {
        var (id, link) = await carrier.OpenMeasureAsync(relay.PublicKey, relay.Endpoint, answerWait, cancellationToken).ConfigureAwait(false);
        return new VpnMeasurementTunnel(carrier, id, link, closeWait);
    }

    public string ProxyUrl => _proxy.ProxyUrl;

    /// <summary>Completes with the exit's reason when the exit says the tunnel is closed.</summary>
    public Task<string> ClosedByExit { get; }

    public async ValueTask DisposeAsync()
    {
        await _proxy.DisposeAsync().ConfigureAwait(false);
        await _carrier.CloseMeasureAsync(_id, _closeWait).ConfigureAwait(false);
    }

    private Task<Stream> Open(string host, int port, CancellationToken cancellationToken) =>
        _carrier.OpenThroughAsync(_id, host, port, OpenTimeout, cancellationToken);
}
