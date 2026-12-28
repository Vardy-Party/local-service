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

    /// <summary>
    /// Puts <paramref name="connectionId"/> in the map before the websocket handshake.
    /// Accepting the socket flushes the 101 response, and the client can finish
    /// ConnectAsync before the handler runs again.
    /// </summary>
    internal bool TryRegister(string connectionId, out VpnClientTunnel? tunnel)
    {
        var created = new VpnClientTunnel();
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
        var link = new RelayLink(
            id,
            payload => SendBinaryAsync(RelayFrames.EncodeData(id, payload), cancellationToken),
            () => SendTextAsync(new { t = "close", id }, CancellationToken.None));
        _links[id] = link;
        await SendTextAsync(new { t = "open", id, host, port }, cancellationToken).ConfigureAwait(false);
        var opened = await link.Opened.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!opened)
        {
            // The exit answered open-failed (it could not reach the host through its tunnel),
            // or the tunnel dropped while waiting: say which, not "offline" for both.
            _links.TryRemove(id, out _);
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
        foreach (var link in _links.Values)
        {
            link.SignalOpen(false);
            link.Complete();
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

        if (!_links.TryGetValue(id, out var link))
        {
            return;
        }

        var kind = RelayFrames.Kind(frame);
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
