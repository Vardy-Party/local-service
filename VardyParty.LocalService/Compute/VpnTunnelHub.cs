using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// The tunnel a watching client holds open. The local-service sends CONNECT
/// along that tunnel. The client carries it to the exit device.
/// </summary>
public sealed class VpnTunnelHub(ILogger<VpnTunnelHub>? logger = null, VpnExitScoreBoard? exitScores = null)
{
    private readonly ConcurrentDictionary<string, VpnClientTunnel> _clients = new(StringComparer.Ordinal);

    /// <summary>Per-host relay outcomes through the exit since LocalService started (log and /vpn).</summary>
    public PopProxyStats RelayStats { get; } = new();

    public bool IsConnected(string connectionId) =>
        _clients.TryGetValue(connectionId, out var tunnel) && tunnel.Connected;

    /// <summary><see cref="IsConnected"/> for a caller that may not have named itself: null then, not false.</summary>
    public bool? CarrierConnected(string? connectionId) =>
        connectionId is null ? null : IsConnected(connectionId);

    public bool HasOpenTunnel() => _clients.Values.Any(tunnel => tunnel.Connected);

    /// <summary>How long the exit has to answer <c>measure-open</c>: its own start limit and a margin.</summary>
    internal TimeSpan MeasureAnswerTimeout { get; set; } = TimeSpan.FromSeconds(25);

    /// <summary>How long the exit has to confirm <c>measure-close</c>.</summary>
    internal TimeSpan MeasureCloseTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>True when <paramref name="connectionId"/>'s carrier is the exit itself and can run a measurement tunnel.</summary>
    public bool CanMeasure(string connectionId) =>
        _clients.TryGetValue(connectionId, out var tunnel) && tunnel.Connected && tunnel.CanMeasure;

    /// <summary>Cancelled when the carrier that <paramref name="connectionId"/> has now is gone, even if another takes its place.</summary>
    internal CancellationToken CarrierLost(string connectionId) =>
        _clients.TryGetValue(connectionId, out var tunnel) ? tunnel.Lost : new CancellationToken(canceled: true);

    /// <summary>True while the carrier still keeps anything for stream <paramref name="stream"/>.</summary>
    internal bool HoldsStream(string connectionId, int stream) =>
        _clients.TryGetValue(connectionId, out var tunnel) && tunnel.HoldsStream(stream);

    /// <summary>True while the exit has said measurement tunnel <paramref name="measure"/> is open and not said it is closed.</summary>
    internal bool MeasurementTunnelIsOpen(string connectionId, int measure) =>
        _clients.TryGetValue(connectionId, out var tunnel) && tunnel.MeasureIsOpen(measure);

    /// <summary>Asks the exit for a measurement tunnel to <paramref name="relay"/>: its public key and address, nothing else.</summary>
    /// <exception cref="VpnMeasurementRefusedException">The exit said why it did not start one.</exception>
    internal Task<VpnMeasurementTunnel> OpenMeasurementTunnelAsync(string connectionId, VpnRelay relay, CancellationToken cancellationToken)
    {
        if (!_clients.TryGetValue(connectionId, out var tunnel) || !tunnel.Connected || !tunnel.CanMeasure)
        {
            throw new IOException("vpn exit is offline");
        }

        return VpnMeasurementTunnel.OpenAsync(tunnel, relay, MeasureAnswerTimeout, MeasureCloseTimeout, cancellationToken);
    }

    /// <summary>
    /// Puts <paramref name="connectionId"/> in the map before the websocket handshake.
    /// Accepting the socket flushes the 101 response, and the client can finish
    /// ConnectAsync before the handler runs again.
    /// </summary>
    internal bool TryRegister(string connectionId, out VpnClientTunnel? tunnel, bool canMeasure = false)
    {
        var created = new VpnClientTunnel { CanMeasure = canMeasure };
        if (!TryAddClient(connectionId, created))
        {
            tunnel = null;
            return false;
        }

        tunnel = created;
        return true;
    }

    /// <summary>
    /// Registers <paramref name="socket"/> for <paramref name="connectionId"/>.
    /// A second socket is rejected while the first is still open.
    /// </summary>
    internal bool TryAttach(string connectionId, WebSocket socket, out VpnClientTunnel? tunnel)
    {
        var created = new VpnClientTunnel();
        created.Bind(socket);
        if (!TryAddClient(connectionId, created))
        {
            tunnel = null;
            return false;
        }

        tunnel = created;
        return true;
    }

    internal void Abandon(string connectionId, VpnClientTunnel tunnel)
    {
        tunnel.FailPending();
        _clients.TryRemove(new KeyValuePair<string, VpnClientTunnel>(connectionId, tunnel));
    }

    private bool TryAddClient(string connectionId, VpnClientTunnel created)
    {
        while (true)
        {
            if (_clients.TryAdd(connectionId, created))
            {
                return true;
            }

            if (!_clients.TryGetValue(connectionId, out var existing))
            {
                continue;
            }

            if (existing.Connected)
            {
                return false;
            }

            if (_clients.TryUpdate(connectionId, created, existing))
            {
                existing.FailPending();
                return true;
            }
        }
    }

    /// <summary>A proxy through <paramref name="connectionId"/>'s tunnel. <paramref name="server"/> is the VPN server it leaves from, for scoring.</summary>
    public PopConnectProxy CreateProxy(string connectionId, string? server = null)
    {
        if (!_clients.TryGetValue(connectionId, out var tunnel) || !tunnel.Connected)
        {
            throw new InvalidOperationException("vpn exit is offline");
        }

        async Task<Stream> Open(string host, int port, CancellationToken ct)
        {
            try
            {
                var stream = await tunnel.OpenAsync(host, port, ct).ConfigureAwait(false);
                exitScores?.RecordOpen(server, host, opened: true);
                return stream;
            }
            catch (VpnDialFailedException)
            {
                // Only a dial the exit says it made counts against the server. The exit also answers open-failed without dialling
                // (backed off, at its relay cap, its own tunnel down), with no reason; a dropped tunnel has none either.
                exitScores?.RecordOpen(server, host, opened: false);
                throw;
            }
        }

        return new PopConnectProxy(Open, Open, RelayStats, logger, server);
    }

}

internal sealed class VpnClientTunnel
{
    private readonly ConcurrentDictionary<int, RelayLink> _links = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly TaskCompletionSource<WebSocket> _bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocket? _socket;
    private int _nextId;
    private int _live = 1;
    // Never disposed: its token is read after the carrier has gone.
    private readonly CancellationTokenSource _lost = new();

    // Measurement tunnels on the exit (protocol section 8). Their ids are separate from stream ids.
    private readonly ConcurrentDictionary<int, VpnMeasureLink> _measures = new();
    private readonly ConcurrentDictionary<int, int> _measureStreams = new();
    private int _nextMeasureId;

    /// <summary>The carrier declared <c>measure</c>. Without it, no measurement frame and no <c>tunnel</c> field is ever sent.</summary>
    public bool CanMeasure { get; init; }

    /// <summary>
    /// True once this tunnel is the map entry. A socket is optional until <see cref="Bind"/>.
    /// After the socket is bound, a closed socket is not connected.
    /// </summary>
    public bool Connected
    {
        get
        {
            if (Volatile.Read(ref _live) == 0)
            {
                return false;
            }

            var socket = Volatile.Read(ref _socket);
            return socket is null || socket.State == WebSocketState.Open;
        }
    }

    /// <summary>Cancelled by <see cref="FailPending"/>.</summary>
    public CancellationToken Lost => _lost.Token;

    public bool HoldsStream(int stream) => _links.ContainsKey(stream);

    public void Bind(WebSocket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        Volatile.Write(ref _socket, socket);
        _bound.TrySetResult(socket);
    }

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken cancellationToken)
    {
        _ = await BoundSocket(cancellationToken).ConfigureAwait(false);
        var id = Interlocked.Increment(ref _nextId);
        var link = NewLink(id, cancellationToken);
        await SendTextAsync(new { t = "open", id, host, port }, cancellationToken).ConfigureAwait(false);
        var opened = await link.Opened.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        return Answered(link, opened, host, port);
    }

    public bool MeasureIsOpen(int measure) => _measures.TryGetValue(measure, out var through) && through.IsOpen;

    /// <summary>A relay open carried by measurement tunnel <paramref name="measure"/>: never by the live one.</summary>
    public async Task<Stream> OpenThroughAsync(int measure, string host, int port, TimeSpan wait, CancellationToken cancellationToken)
    {
        if (!MeasureIsOpen(measure))
        {
            throw new IOException("the measurement tunnel is not open");
        }

        var id = Interlocked.Increment(ref _nextId);
        // Never cancelled, data included: cancelling a socket send would drop the carrier.
        var link = NewLink(id, CancellationToken.None);
        _measureStreams[id] = measure;
        bool opened;
        try
        {
            await SendTextAsync(new { t = "open", id, host, port, tunnel = measure }, CancellationToken.None)
                .WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            opened = await link.Opened.Task.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            _links.TryRemove(id, out _);
            _measureStreams.TryRemove(id, out _);
            link.Stream.Dispose();
            if (ex is TimeoutException)
            {
                throw new IOException($"vpn exit did not answer for {host}:{port}");
            }

            throw;
        }

        return Answered(link, opened, host, port);
    }

    /// <summary>Asks the exit for a measurement tunnel and waits for its answer. Throws when it does not give one.</summary>
    public async Task<(int Id, VpnMeasureLink Link)> OpenMeasureAsync(
        string publicKey, string endpoint, TimeSpan wait, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextMeasureId);
        var link = new VpnMeasureLink();
        _measures[id] = link;
        try
        {
            if (!Connected)
            {
                throw new IOException("vpn exit is offline");
            }

            await SendTextAsync(new { t = "measure-open", id, publicKey, endpoint }, CancellationToken.None)
                .WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            var failure = await link.Answer.Task.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                _measures.TryRemove(id, out _);
                throw new VpnMeasurementRefusedException(failure);
            }

            return (id, link);
        }
        catch (Exception ex) when (ex is not VpnMeasurementRefusedException)
        {
            // No answer, or the run stopped while waiting: the exit may still start it, so it is told to close.
            await CloseMeasureAsync(id, TimeSpan.Zero).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Closes a measurement tunnel and waits, for a limited time, for the exit to say it has. Never throws.</summary>
    public async Task CloseMeasureAsync(int id, TimeSpan wait)
    {
        if (!_measures.TryGetValue(id, out var link))
        {
            return;
        }

        try
        {
            if (!link.Closed.Task.IsCompleted && Connected)
            {
                var sent = SendTextAsync(new { t = "measure-close", id }, CancellationToken.None);
                await sent.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                if (wait > TimeSpan.Zero)
                {
                    await link.Closed.Task.WaitAsync(wait).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is TimeoutException or WebSocketException or ObjectDisposedException or IOException
                                       or OperationCanceledException)
        {
            // The exit closes it itself after its time limit, or with the carrier.
        }
        finally
        {
            _measures.TryRemove(id, out _);
            FailStreams(id);
        }
    }

    private RelayLink NewLink(int id, CancellationToken cancellationToken)
    {
        var link = new RelayLink(
            id,
            payload => SendBinaryAsync(RelayFrames.EncodeData(id, payload), cancellationToken),
            () => SendTextAsync(new { t = "close", id }, CancellationToken.None));
        _links[id] = link;
        return link;
    }

    private Stream Answered(RelayLink link, bool opened, string host, int port)
    {
        var id = link.Id;
        if (!opened)
        {
            // The exit answered open-failed (it could not reach the host through its tunnel),
            // or the tunnel dropped while waiting: say which, not "offline" for both.
            _links.TryRemove(id, out _);
            _measureStreams.TryRemove(id, out _);
            var why = link.OpenFailure is { } reason ? $": {reason}" : "";
            var message = Connected
                ? $"vpn exit could not open {host}:{port}{why}"
                : "vpn exit is offline";
            throw link.DialReason is { } dialled ? new VpnDialFailedException(message, dialled) : new IOException(message);
        }

        return link.Stream;
    }

    public void FailPending()
    {
        Volatile.Write(ref _live, 0);
        _bound.TrySetCanceled();
        // Before the streams fail, so that what was waiting on them sees why.
        _lost.Cancel();
        foreach (var link in _links.Values)
        {
            link.SignalOpen(false);
            link.Complete();
        }

        foreach (var measure in _measures.Values)
        {
            measure.Lost();
        }
    }

    /// <summary>A measurement tunnel is gone: what it carried ends, answered or not.</summary>
    private void FailStreams(int measure)
    {
        foreach (var (id, through) in _measureStreams)
        {
            if (through == measure && _measureStreams.TryRemove(id, out _) && _links.TryRemove(id, out var link))
            {
                link.SignalOpen(false);
                link.Complete();
            }
        }
    }

    private void HandleMeasure(string kind, int id, JsonElement frame)
    {
        if (!_measures.TryGetValue(id, out var measure))
        {
            return;
        }

        var reason = frame.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null;
        if (kind == "measure-opened")
        {
            measure.Opened();
        }
        else if (kind == "measure-failed")
        {
            measure.Failed(VpnMeasureLink.FailureReason(reason));
        }
        else if (kind == "measure-closed")
        {
            measure.ClosedByExit(VpnMeasureLink.ClosedReason(reason));
            FailStreams(id);
        }
    }

    public async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        var socket = Volatile.Read(ref _socket) ?? throw new InvalidOperationException("vpn exit is offline");
        var buffer = new byte[RelayFrames.MaxPayload + 64];
        while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            var bytes = message.ToArray();
            if (result.MessageType == WebSocketMessageType.Text)
            {
                HandleText(Encoding.UTF8.GetString(bytes));
            }
            else if (RelayFrames.TryDecodeData(bytes, out var streamId, out var payload)
                     && _links.TryGetValue(streamId, out var link))
            {
                link.Push(payload);
            }
        }
    }

    private void HandleText(string json)
    {
        JsonElement frame;
        try
        {
            frame = RelayFrames.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        if (!frame.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out var id))
        {
            return;
        }

        var kind = RelayFrames.Kind(frame);
        if (kind.StartsWith("measure-", StringComparison.Ordinal))
        {
            HandleMeasure(kind, id, frame);
            return;
        }

        if (!_links.TryGetValue(id, out var link))
        {
            return;
        }

        if (kind == "opened")
        {
            link.SignalOpen(true);
        }
        else if (kind == "open-failed")
        {
            link.SignalOpenFailed(RelayOpenFailure.Describe(frame), RelayOpenFailure.DialReason(frame));
            link.Complete();
        }
        else if (kind == "close")
        {
            link.Complete();
        }
    }

    private async Task SendTextAsync(object payload, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(RelayFrames.Text(payload));
        await SendRawAsync(bytes, WebSocketMessageType.Text, cancellationToken).ConfigureAwait(false);
    }

    private Task SendBinaryAsync(byte[] payload, CancellationToken cancellationToken) =>
        SendRawAsync(payload, WebSocketMessageType.Binary, cancellationToken);

    private async Task SendRawAsync(byte[] payload, WebSocketMessageType type, CancellationToken cancellationToken)
    {
        await _send.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var socket = Volatile.Read(ref _socket);
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(payload, type, true, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _send.Release();
        }
    }

    private async ValueTask<WebSocket> BoundSocket(CancellationToken cancellationToken)
    {
        var socket = Volatile.Read(ref _socket);
        if (socket is not null)
        {
            return socket;
        }

        try
        {
            return await _bound.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("vpn exit is offline");
        }
    }
}
