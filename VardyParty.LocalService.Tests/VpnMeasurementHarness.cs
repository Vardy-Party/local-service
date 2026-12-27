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

/// <summary>Tunnels that are fake internets: which links a server can read is all that differs between them.</summary>
internal sealed class FakeTunnels : IVpnMeasurementTunnels
{
    public bool Available { get; set; } = true;

    /// <summary>How many of the sample links each server can read, by host name of the server. Unlisted servers read none.</summary>
    public ConcurrentDictionary<string, int> Readable { get; } = new();

    public ConcurrentQueue<VpnRelay> Started { get; } = new();

    private int _open;

    private int _mostOpen;

    public int Open => Volatile.Read(ref _open);

    public int MostOpen => Volatile.Read(ref _mostOpen);

    public HashSet<string> Failing { get; } = [];

    /// <summary>Servers whose tunnel closes and then reports a fault.</summary>
    public HashSet<string> FailingToClose { get; } = [];

    /// <summary>Everything asked of any tunnel.</summary>
    public ConcurrentQueue<string> Requested { get; } = new();

    public async Task<IVpnMeasurementTunnel> StartAsync(string conf, VpnRelay relay, CancellationToken cancellationToken)
    {
        await Task.Yield();
        Started.Enqueue(relay);
        if (Failing.Contains(relay.Hostname))
        {
            throw new InvalidOperationException("fictional tunnel fault");
        }

        var open = Interlocked.Increment(ref _open);
        InterlockedMax(ref _mostOpen, open);
        var internet = new FakeInternet(address =>
        {
            Requested.Enqueue(address);
            return Playlist(address, Readable.GetValueOrDefault(relay.Hostname));
        });
        return new Tunnel(this, internet, FailingToClose.Contains(relay.Hostname));
    }

    /// <summary>Link n (from the address's <c>/link-n.m3u8</c>) is readable when n is below <paramref name="readable"/>.</summary>
    public static string? Playlist(string address, int readable)
    {
        var name = new Uri(address).Segments[^1];
        var number = int.Parse(name["link-".Length..^".m3u8".Length]);
        return number < readable ? "#EXTM3U\n#EXT-X-TARGETDURATION:4\n" : null;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    private sealed class Tunnel(FakeTunnels owner, FakeInternet internet, bool failsToClose) : IVpnMeasurementTunnel
    {
        public string ProxyUrl => internet.ProxyUrl;

        public async ValueTask DisposeAsync()
        {
            Interlocked.Decrement(ref owner._open);
            await internet.DisposeAsync();
            if (failsToClose)
            {
                throw new InvalidOperationException("fictional close fault");
            }
        }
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

/// <summary>Plays the exit device: opens what it is asked and answers each request from <paramref name="answer"/>.</summary>
internal sealed class FakeExitDevice : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly WebSocket _socket;

    public FakeExitDevice(WebSocket socket, Func<string, string?> answer)
    {
        _socket = socket;
        _loop = RunAsync(answer);
    }

    public ConcurrentQueue<string> Requested { get; } = new();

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
                    var frame = JsonDocument.Parse(buffer.AsMemory(0, received.Count)).RootElement;
                    if (frame.GetProperty("t").GetString() == "open")
                    {
                        await SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "opened", id = frame.GetProperty("id").GetInt32() }), WebSocketMessageType.Text);
                    }
                }
                else if (received.MessageType == WebSocketMessageType.Binary
                         && RelayFrames.TryDecodeData(buffer.AsSpan(0, received.Count), out var id, out var payload))
                {
                    var request = Encoding.ASCII.GetString(payload).Split(' ');
                    var host = Encoding.ASCII.GetString(payload).Split("Host: ")[1].Split('\r')[0];
                    var address = $"http://{host}{request[1]}";
                    Requested.Enqueue(address);
                    await SendAsync(RelayFrames.EncodeData(id, FakeInternet.Response(answer(address))), WebSocketMessageType.Binary);
                    await SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { t = "close", id }), WebSocketMessageType.Text);
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            // the test is over
        }
    }

    private Task SendAsync(byte[] data, WebSocketMessageType type) => _socket.SendAsync(data, type, true, _stop.Token);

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

    /// <param name="currentReads">How many of the links the exit's own server can read.</param>
    /// <param name="links">How many recent links there are, one per site.</param>
    public static async Task<VpnMeasurementHarness> StartAsync(
        int currentReads = 0,
        int links = 8,
        string? exitHostname = null,
        VpnRelay[]? relays = null,
        IPluginHost? plugins = null)
    {
        var tunnels = new FakeTunnels();
        var resolvers = new FakeResolvers();
        var source = new FakeRelaySource(FictionalRelays.Json(relays ?? [FictionalRelays.Current, FictionalRelays.Near, FictionalRelays.Far]));
        var connection = "viewer-measure-" + Guid.NewGuid().ToString("N");
        var token = "";
        var probe = new ExitProbe(exitHostname ?? FictionalRelays.Current.Hostname);
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(
            connection,
            probe,
            plugins,
            services: collection =>
            {
                collection.RemoveAll<IVpnMeasurementTunnels>();
                collection.AddSingleton<IVpnMeasurementTunnels>(tunnels);
                collection.RemoveAll<IVpnSampleResolvers>();
                collection.AddSingleton<IVpnSampleResolvers>(resolvers);
                collection.RemoveAll<IVpnRelaySource>();
                collection.AddSingleton<IVpnRelaySource>(source);
            },
            enabled: issued => token = issued);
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
            Exit = new FakeExitDevice(socket, address => FakeTunnels.Playlist(address, currentReads)),
            Log = log,
            Tunnels = tunnels,
            Resolvers = resolvers,
            Relays = source,
            Probe = probe
        };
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
