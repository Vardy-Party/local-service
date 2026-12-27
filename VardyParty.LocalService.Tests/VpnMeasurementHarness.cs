using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>The made-up provider: servers, and the relay list that names them.</summary>
internal static class FictionalRelays
{
    public static VpnRelay Relay(int number, string countryCode, string city, double latitude, double longitude) => new(
        $"{countryCode.ToLowerInvariant()}-{city.ToLowerInvariant()}-wg-{number:000}",
        city,
        "Land " + countryCode,
        countryCode,
        latitude,
        longitude,
        $"192.0.2.{number}",
        Convert.ToBase64String(Enumerable.Repeat((byte)(number + 1), 32).ToArray()));

    /// <summary>Server 1 is the one the exit uses; the rest are ever further from country AA.</summary>
    public static readonly VpnRelay Current = Relay(1, "AA", "Alder", 0, 0);

    public static readonly VpnRelay Near = Relay(2, "AA", "Birch", 1, 1);

    public static readonly VpnRelay Far = Relay(3, "BB", "Cedar", 5, 5);

    public static string Json(params VpnRelay[] relays) => JsonSerializer.Serialize(new
    {
        locations = relays
            .GroupBy(Code)
            .ToDictionary(group => group.Key, group => new
            {
                country = group.First().Country,
                city = group.First().City,
                latitude = group.First().Latitude,
                longitude = group.First().Longitude
            }),
        wireguard = new
        {
            relays = relays.Select(relay => new
            {
                hostname = relay.Hostname,
                location = Code(relay),
                active = true,
                ipv4_addr_in = relay.Address,
                public_key = relay.PublicKey
            })
        }
    });

    private static string Code(VpnRelay relay) => $"{relay.CountryCode.ToLowerInvariant()}-{relay.City.ToLowerInvariant()}";
}

/// <summary>A loopback HTTP proxy that answers every request itself: the internet as seen from one server.</summary>
internal sealed class FakeInternet : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string?> _answer;
    private readonly Task _loop;

    public FakeInternet(Func<string, string?> answer)
    {
        _answer = answer;
        _listener.Start();
        ProxyUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _loop = AcceptAsync();
    }

    public string ProxyUrl { get; }

    public ConcurrentQueue<string> Requested { get; } = new();

    /// <summary>The whole HTTP answer for a request line's address; null answers 403.</summary>
    public static byte[] Response(string? body)
    {
        var bytes = Encoding.UTF8.GetBytes(body ?? "");
        var head = $"HTTP/1.1 {(body is null ? "403 Forbidden" : "200 OK")}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        return [.. Encoding.ASCII.GetBytes(head), .. bytes];
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException
                                       || (ex is InvalidOperationException && _stop.IsCancellationRequested))
        {
            // closed: a listener stopped between two accepts says "not listening"
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var request = new StringBuilder();
            var buffer = new byte[4096];
            while (!request.ToString().Contains("\r\n\r\n"))
            {
                var read = await stream.ReadAsync(buffer, _stop.Token);
                if (read == 0)
                {
                    return;
                }

                request.Append(Encoding.ASCII.GetString(buffer, 0, read));
            }

            var line = request.ToString().Split(' ');
            var address = line[1];
            if (line[0] == "CONNECT")
            {
                // As a tunnel's proxy is used: agree, then answer the request sent through it.
                await stream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), _stop.Token);
                request.Clear();
                while (!request.ToString().Contains("\r\n\r\n"))
                {
                    var read = await stream.ReadAsync(buffer, _stop.Token);
                    if (read == 0)
                    {
                        return;
                    }

                    request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                }

                var host = address.EndsWith(":80", StringComparison.Ordinal) ? address[..^3] : address;
                address = "http://" + host + request.ToString().Split(' ')[1];
            }

            Requested.Enqueue(address);
            await stream.WriteAsync(Response(_answer(address)), _stop.Token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        await _loop;
    }
}

/// <summary>The measurement tunnels of the fake exit device: which links a server can read is all that differs between them.</summary>
internal sealed class FakeTunnels
{
    /// <summary>False: the carrier does not declare <c>measure</c>.</summary>
    public bool Available { get; init; } = true;

    /// <summary>How many of the sample links each server can read, by host name of the server. Unlisted servers read none.</summary>
    public ConcurrentDictionary<string, int> Readable { get; } = new();

    public ConcurrentQueue<VpnRelay> Started { get; } = new();

    private int _open;

    private int _mostOpen;

    public int Open => Volatile.Read(ref _open);

    public int MostOpen => Volatile.Read(ref _mostOpen);

    /// <summary>What <c>measure-failed</c> says for a server, by host name.</summary>
    public ConcurrentDictionary<string, string> Failing { get; } = new();

    /// <summary>What <c>measure-closed</c> says instead of an answer to <c>measure-open</c>, by host name.</summary>
    public ConcurrentDictionary<string, string> ClosingWhileStarting { get; } = new();

    /// <summary>Servers whose <c>measure-open</c> is never answered.</summary>
    public HashSet<string> Silent { get; } = [];

    /// <summary>Servers whose <c>measure-close</c> is never confirmed.</summary>
    public HashSet<string> Unconfirmed { get; } = [];

    /// <summary>Everything asked of any tunnel.</summary>
    public ConcurrentQueue<string> Requested { get; } = new();

    public void Opened()
    {
        var open = Interlocked.Increment(ref _open);
        int seen;
        while (open > (seen = Volatile.Read(ref _mostOpen)) && Interlocked.CompareExchange(ref _mostOpen, open, seen) != seen)
        {
        }
    }

    public void Closed() => Interlocked.Decrement(ref _open);

    /// <summary>Link n (from the address's <c>/link-n.m3u8</c>) is readable when n is below <paramref name="readable"/>.</summary>
    public static string? Playlist(string address, int readable)
    {
        var name = new Uri(address).Segments[^1];
        var number = int.Parse(name["link-".Length..^".m3u8".Length]);
        return number < readable ? "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" : null;
    }
}

/// <summary>Resolves link n of the fictional sites to a playlist of the same number.</summary>
internal sealed class FakeResolvers : IVpnSampleResolvers
{
    private int _created;
    private int _disposed;

    public int Created => Volatile.Read(ref _created);

    public int Disposed => Volatile.Read(ref _disposed);

    /// <summary>When set, every resolve waits for it (or for cancellation).</summary>
    public TaskCompletionSource? Hold { get; set; }

    public TaskCompletionSource Resolving { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary><see cref="Hold"/> applies only from this resolver on (the first is 1).</summary>
    public int HoldFrom { get; set; } = 1;

    public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Run as each resolve starts, with its token.</summary>
    public Action<CancellationToken>? OnResolve { get; set; }

    public string PlaylistHost { get; set; } = "cdn.example.test";

    private int _resolving;
    private int _mostAtOnce;

    public int MostAtOnce => Volatile.Read(ref _mostAtOnce);

    public bool Available(IServiceProvider services) => true;

    public IVpnSampleResolver Create(IServiceProvider services)
    {
        Interlocked.Increment(ref _created);
        return new Resolver(this, Created);
    }

    private sealed class Resolver(FakeResolvers owner, int number) : IVpnSampleResolver
    {
        public async Task<VpnResolvedStream?> ResolveAsync(VpnExitSample sample, string proxyUrl, CancellationToken cancellationToken)
        {
            owner.OnResolve?.Invoke(cancellationToken);
            owner.Resolving.TrySetResult();
            var atOnce = Interlocked.Increment(ref owner._resolving);
            int most;
            while (atOnce > (most = owner.MostAtOnce) && Interlocked.CompareExchange(ref owner._mostAtOnce, atOnce, most) != most)
            {
            }

            try
            {
                // Long enough for the other resolves of this server to be running too.
                await Task.Delay(20, cancellationToken);
                if (number >= owner.HoldFrom && owner.Hold is { } hold)
                {
                    owner.Held.TrySetResult();
                    await hold.Task.WaitAsync(cancellationToken);
                }

                var link = new Uri(sample.Url).Host.Split('.')[0]["site".Length..];
                return new VpnResolvedStream($"http://{owner.PlaylistHost}/link-{link}.m3u8", new Dictionary<string, string>());
            }
            finally
            {
                Interlocked.Decrement(ref owner._resolving);
            }
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref owner._disposed);
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class FakeRelaySource(string json) : IVpnRelaySource
{
    public ConcurrentQueue<string> Proxies { get; } = new();

    public Task<string> ReadAsync(string proxyUrl, CancellationToken cancellationToken)
    {
        Proxies.Enqueue(proxyUrl);
        return Task.FromResult(json);
    }
}

/// <summary>The host's own network is in country AA; through the exit it is <paramref name="exitHostname"/>.</summary>
internal sealed class ExitProbe(string? exitHostname) : IVpnSelfTestProbe
{
    /// <summary>When set, the server the exit is on now.</summary>
    public Func<string?>? Hostname { get; set; }

    public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken) =>
        Task.FromResult(proxyUrl is null
            ? new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "Land AA", null, Asn: "AS64500", CountryIso: "AA", AsnSource: "echo")
            : new VpnSelfTestProbeResult(
                true, true, "203.0.113.50", null, null, "Exitland", null,
                ExitHostname: Hostname is null ? exitHostname : Hostname(), Asn: "AS64501", CountryIso: "XL", AsnSource: "echo"));
}

/// <summary>Plays the exit device over the real carrier socket: live opens, measurement tunnels and the opens they carry.</summary>
internal sealed class FakeExitDevice : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _send = new(1, 1);
    private readonly Task _loop;
    private readonly WebSocket _socket;
    private readonly FakeTunnels _tunnels;
    private readonly IReadOnlyList<VpnRelay> _relays;
    private readonly ConcurrentDictionary<int, VpnRelay> _measures = new();
    private readonly Dictionary<int, VpnRelay> _streams = [];

    public FakeExitDevice(WebSocket socket, Func<string, string?> answer, FakeTunnels tunnels, IReadOnlyList<VpnRelay> relays)
    {
        _socket = socket;
        _tunnels = tunnels;
        _relays = relays;
        _loop = RunAsync(answer);
    }

    /// <summary>What went out through the live tunnel.</summary>
    public ConcurrentQueue<string> Requested { get; } = new();

    /// <summary>Every text frame the service sent.</summary>
    public ConcurrentQueue<JsonElement> Frames { get; } = new();

    /// <summary>Closes the open measurement tunnel on the exit's own account.</summary>
    public async Task CloseByExitAsync(string reason)
    {
        foreach (var id in _measures.Keys)
        {
            if (_measures.TryRemove(id, out _))
            {
                _tunnels.Closed();
                await SendTextAsync(new { t = "measure-closed", id, reason });
            }
        }
    }

    /// <summary>The carrier goes away, as when the device leaves the network.</summary>
    public async Task DropAsync()
    {
        await _send.WaitAsync();
        try
        {
            await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "gone", _stop.Token);
        }
        finally
        {
            _send.Release();
        }
    }

    private async Task RunAsync(Func<string, string?> answer)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (_socket.State == WebSocketState.Open)
            {
                var received = await _socket.ReceiveAsync(buffer, _stop.Token);
                if (received.MessageType == WebSocketMessageType.Text)
                {
                    using var document = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
                    var frame = document.RootElement.Clone();
                    Frames.Enqueue(frame);
                    await AnswerAsync(frame);
                }
                else if (received.MessageType == WebSocketMessageType.Binary
                         && RelayFrames.TryDecodeData(buffer.AsSpan(0, received.Count), out var id, out var payload))
                {
                    var request = Encoding.ASCII.GetString(payload).Split(' ');
                    var host = Encoding.ASCII.GetString(payload).Split("Host: ")[1].Split('\r')[0];
                    var address = $"http://{host}{request[1]}";
                    var through = _streams.GetValueOrDefault(id);
                    (through is null ? Requested : _tunnels.Requested).Enqueue(address);
                    var body = through is null
                        ? answer(address)
                        : FakeTunnels.Playlist(address, _tunnels.Readable.GetValueOrDefault(through.Hostname));
                    await SendAsync(RelayFrames.EncodeData(id, FakeInternet.Response(body)), WebSocketMessageType.Binary);
                    await SendTextAsync(new { t = "close", id });
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            // the test is over
        }
    }

    private async Task AnswerAsync(JsonElement frame)
    {
        var id = frame.GetProperty("id").GetInt32();
        switch (frame.GetProperty("t").GetString())
        {
            case "measure-open":
                var key = frame.GetProperty("publicKey").GetString();
                var endpoint = frame.GetProperty("endpoint").GetString();
                var relay = _relays.Single(candidate => candidate.PublicKey == key && candidate.Endpoint == endpoint);
                _tunnels.Started.Enqueue(relay);
                if (_tunnels.Silent.Contains(relay.Hostname))
                {
                    return;
                }

                if (_tunnels.ClosingWhileStarting.TryGetValue(relay.Hostname, out var closed))
                {
                    await SendTextAsync(new { t = "measure-closed", id, reason = closed });
                    return;
                }

                if (_tunnels.Failing.TryGetValue(relay.Hostname, out var reason))
                {
                    await SendTextAsync(new { t = "measure-failed", id, reason });
                    return;
                }

                _measures[id] = relay;
                _tunnels.Opened();
                await SendTextAsync(new { t = "measure-opened", id });
                return;
            case "measure-close":
                if (_measures.TryRemove(id, out var closing))
                {
                    _tunnels.Closed();
                    if (!_tunnels.Unconfirmed.Contains(closing.Hostname))
                    {
                        await SendTextAsync(new { t = "measure-closed", id, reason = "requested" });
                    }
                }

                return;
            case "open":
                if (frame.TryGetProperty("tunnel", out var tunnel))
                {
                    if (!_measures.TryGetValue(tunnel.GetInt32(), out var carrier))
                    {
                        await SendTextAsync(new { t = "open-failed", id });
                        return;
                    }

                    _streams[id] = carrier;
                }

                await SendTextAsync(new { t = "opened", id });
                return;
        }
    }

    private Task SendTextAsync(object frame) => SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text);

    private async Task SendAsync(byte[] data, WebSocketMessageType type)
    {
        await _send.WaitAsync(_stop.Token);
        try
        {
            await _socket.SendAsync(data, type, true, _stop.Token);
        }
        finally
        {
            _send.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _loop;
    }
}

/// <summary>The real host with a live VPN exit, and fakes for everything outside this machine.</summary>
internal sealed class VpnMeasurementHarness : IAsyncDisposable
{
    public required WebApplicationFactory<Program> Factory { get; init; }
    public required HttpClient Client { get; init; }
    public required string Connection { get; init; }
    public required string Token { get; init; }
    public required FakeExitDevice Exit { get; init; }
    public required ListLoggerProvider Log { get; init; }
    public required FakeTunnels Tunnels { get; init; }
    public required FakeResolvers Resolvers { get; init; }
    public required FakeRelaySource Relays { get; init; }
    public required ExitProbe Probe { get; init; }

    public VpnExitMeasurement Measurement => Factory.Services.GetRequiredService<VpnExitMeasurement>();

    public VpnTunnelHub Hub => Factory.Services.GetRequiredService<VpnTunnelHub>();

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(20, limit.Token);
        }
    }

    public Task WaitForMeasureOpenAsync() =>
        UntilAsync(() => Exit.Frames.Any(frame => frame.GetProperty("t").GetString() == "measure-open"));

    /// <summary>Waits until the service has read a <c>measure-closed</c> for the first tunnel it asked for.</summary>
    public Task WaitForClosedByExitAsync()
    {
        var tunnel = Exit.Frames.First(frame => frame.GetProperty("t").GetString() == "measure-open").GetProperty("id").GetInt32();
        return UntilAsync(() => !Hub.MeasurementTunnelIsOpen(Connection, tunnel));
    }

    /// <param name="currentReads">How many of the links the exit's own server can read.</param>
    /// <param name="links">How many recent links there are, one per site.</param>
    public static async Task<VpnMeasurementHarness> StartAsync(
        int currentReads = 0,
        int links = 8,
        string? exitHostname = null,
        VpnRelay[]? relays = null,
        IPluginHost? plugins = null,
        bool canMeasure = true)
    {
        var tunnels = new FakeTunnels { Available = canMeasure };
        var all = relays ?? [FictionalRelays.Current, FictionalRelays.Near, FictionalRelays.Far];
        var resolvers = new FakeResolvers();
        var source = new FakeRelaySource(FictionalRelays.Json(all));
        var connection = "viewer-measure-" + Guid.NewGuid().ToString("N");
        var token = "";
        var probe = new ExitProbe(exitHostname ?? FictionalRelays.Current.Hostname);
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(
            connection,
            probe,
            plugins,
            services: collection =>
            {
                collection.RemoveAll<IVpnSampleResolvers>();
                collection.AddSingleton<IVpnSampleResolvers>(resolvers);
                collection.RemoveAll<IVpnRelaySource>();
                collection.AddSingleton<IVpnRelaySource>(source);
            },
            enabled: issued => token = issued,
            carrierFeatures: canMeasure ? "measure" : null);
        var samples = factory.Services.GetRequiredService<VpnExitSamples>();
        for (var link = 0; link < links; link++)
        {
            samples.Record($"https://site{link}.example.test/match", null);
        }

        return new VpnMeasurementHarness
        {
            Factory = factory,
            Client = client,
            Connection = connection,
            Token = token,
            Exit = new FakeExitDevice(socket, address => FakeTunnels.Playlist(address, currentReads), tunnels, all),
            Log = log,
            Tunnels = tunnels,
            Resolvers = resolvers,
            Relays = source,
            Probe = probe
        };
    }

    /// <summary>The exit device leaves and comes straight back under the same connection id.</summary>
    public async Task<FakeExitDevice> ReconnectAsync()
    {
        await Exit.DropAsync();
        await UntilAsync(() => !Hub.IsConnected(Connection));
        var client = Factory.Server.CreateWebSocketClient();
        client.ConfigureRequest = request =>
        {
            request.Headers["X-Vardy-Connection"] = Connection;
            request.Headers[VpnSession.TunnelTokenHeader] = Token;
            request.Headers[VpnMeasurementTunnel.FeaturesHeader] = VpnMeasurementTunnel.MeasureFeature;
        };
        var socket = await client.ConnectAsync(
            new UriBuilder(Factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri, CancellationToken.None);
        await UntilAsync(() => Hub.IsConnected(Connection));
        return new FakeExitDevice(socket, _ => null, new FakeTunnels(), []);
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string? token)
    {
        using var request = new HttpRequestMessage(method, "/vpn/measure");
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", Connection);
        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
        }

        return await Client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>Starts a measurement as the exit owner, waits for it to end and returns what <c>GET /vpn</c> says of it.</summary>
    public async Task<JsonElement> MeasureAsync()
    {
        using var started = await SendAsync(HttpMethod.Post, Token);
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        return await ResultAsync();
    }

    public async Task<JsonElement> ResultAsync()
    {
        await Measurement.Running.WaitAsync(TimeSpan.FromSeconds(60));
        using var vpn = JsonDocument.Parse(await Client.GetStringAsync("/vpn"));
        return vpn.RootElement.GetProperty("measurement").Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await Exit.DisposeAsync();
        await Factory.DisposeAsync();
    }
}
