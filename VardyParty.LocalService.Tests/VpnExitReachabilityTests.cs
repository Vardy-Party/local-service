using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// <c>POST /vpn/ready</c> marks an exit ready only when this service can open a TCP connection to the address watchers are
/// handed (local-service #78). Runs on its own because it connects to ports it has just closed (issue 74).
/// </summary>
[Collection(nameof(ClosedPortCollection))]
public sealed class VpnExitReachabilityTests
{
    private const string Owner = "windows-grey-owl";
    private const string Watcher = "tv-blue-heron";
    private const string ListenHost = "192.168.55.20";

    // Unit

    [Fact]
    public async Task Probe_WhenSomethingListens_Connects()
    {
        // Arrange
        using var listener = Listen(out var port);
        var probe = new TcpVpnExitReachabilityProbe();

        // Act
        var connected = await probe.CanConnectAsync(new VpnExitEndpoint("127.0.0.1", port), CancellationToken.None);

        // Assert
        Assert.True(connected);
    }

    [Fact]
    public async Task Probe_WhenNothingListens_DoesNotConnect()
    {
        // Arrange
        var port = ClosedPort();
        var probe = new TcpVpnExitReachabilityProbe();

        // Act
        var connected = await probe.CanConnectAsync(new VpnExitEndpoint("127.0.0.1", port), CancellationToken.None);

        // Assert
        Assert.False(connected);
    }

    [Fact(Timeout = 30000)]
    public async Task Probe_WhenNothingAnswersAtAll_GivesUp()
    {
        // Arrange: a documentation address, which drops the connection (or has no route).
        var probe = new TcpVpnExitReachabilityProbe(TimeSpan.FromMilliseconds(200));

        // Act
        var connected = await probe.CanConnectAsync(new VpnExitEndpoint("192.0.2.1", 48732), CancellationToken.None);

        // Assert
        Assert.False(connected);
    }

    [Fact]
    public async Task Probe_WhenTheCallerLeaves_IsCancelled_NotReportedAsBlocked()
    {
        // Arrange
        var probe = new TcpVpnExitReachabilityProbe();
        using var left = new CancellationTokenSource();
        await left.CancelAsync();

        // Act
        var call = probe.CanConnectAsync(new VpnExitEndpoint("192.0.2.1", 48732), left.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    // Business rules

    [Fact]
    public async Task WhenTheExitCannotBeReached_ItIsNotReady_TheOwnerIsToldWhy_AndAWatcherStaysClosed()
    {
        // Arrange
        var probe = new ScriptedReachability(_ => Task.FromResult(false));
        await using var exit = await Exit.StartAsync(probe, listenPort: 48732);

        // Act
        using var ready = await exit.MarkReadyAsync();
        using var play = await exit.PlayAsWatcherAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, ready.StatusCode);
        Assert.Equal(TcpVpnExitReachabilityProbe.UnreachableError, await ErrorOf(ready));
        Assert.False(await exit.IsReadyAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
        Assert.Equal(new VpnExitEndpoint(ListenHost, 48732), Assert.Single(probe.Asked));
    }

    [Fact]
    public async Task WhenAReadyExitStopsBeingReachable_ItIsNoLongerReady()
    {
        // Arrange
        var reachable = true;
        var probe = new ScriptedReachability(_ => Task.FromResult(reachable));
        await using var exit = await Exit.StartAsync(probe, listenPort: 48732);
        using var first = await exit.MarkReadyAsync();
        Assert.True(await exit.IsReadyAsync());
        reachable = false;

        // Act
        using var second = await exit.MarkReadyAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.False(await exit.IsReadyAsync());
    }

    [Fact]
    public async Task WhenAConnectedOwnerKeepsFailingTheCheck_ItsClaimIsNotReleasedAsOwnerGone()
    {
        // Arrange
        var reachable = true;
        var probe = new ScriptedReachability(_ => Task.FromResult(reachable));
        await using var exit = await Exit.StartAsync(probe, listenPort: 48732);
        using var first = await exit.MarkReadyAsync();
        Assert.True(await exit.IsReadyAsync());
        reachable = false;
        using var second = await exit.MarkReadyAsync();

        // Act
        exit.PassOwnerGoneGrace();
        using var third = await exit.MarkReadyAsync();
        using var play = await exit.PlayAsWatcherAsync();

        // Assert: still the owner's claim, still closed to watchers, and the owner is still told why.
        Assert.True(await exit.IsEnabledAsync());
        Assert.Equal(HttpStatusCode.Conflict, third.StatusCode);
        Assert.Equal(TcpVpnExitReachabilityProbe.UnreachableError, await ErrorOf(third));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
    }

    [Fact]
    public async Task WhenTheClaimMovesToAnotherPortWhileItIsChecked_TheNewPortIsNotReady()
    {
        // Arrange
        Exit? exit = null;
        var probe = new ScriptedReachability(async _ =>
        {
            await exit!.EnableAsync(48999);
            return true;
        });
        await using var started = exit = await Exit.StartAsync(probe, listenPort: 48732);

        // Act
        using var ready = await exit.MarkReadyAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.False(await exit.IsReadyAsync());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task WhenTheCallWouldNotClaimTheExit_NothingIsProbed(bool ready, bool rightToken)
    {
        // Arrange
        var probe = new ScriptedReachability(_ => Task.FromResult(true));
        await using var exit = await Exit.StartAsync(probe, listenPort: 48732);

        // Act
        using var response = await exit.MarkReadyAsync(ready, rightToken ? null : "not-the-token");

        // Assert
        Assert.Empty(probe.Asked);
        Assert.False(await exit.IsReadyAsync());
    }

    // End to end: the real TCP probe behind the real route. The claim must name a LAN address, and listening on one can raise a
    // firewall prompt on a developer's PC, so the connection is made to the claimed port on loopback.

    [Fact]
    public async Task AnExitWhosePortIsOpen_IsMarkedReady()
    {
        // Arrange
        using var listener = Listen(out var port);
        await using var exit = await Exit.StartAsync(new LoopbackReachability(), port);

        // Act
        using var ready = await exit.MarkReadyAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.True(await exit.IsReadyAsync());
    }

    [Fact]
    public async Task AnExitWhosePortIsBlocked_IsNotMarkedReady()
    {
        // Arrange
        await using var exit = await Exit.StartAsync(new LoopbackReachability(), ClosedPort());

        // Act
        using var ready = await exit.MarkReadyAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, ready.StatusCode);
        Assert.False(await exit.IsReadyAsync());
    }

    [Fact]
    public async Task AnExitWhosePortStopsAnswering_KeepsItsClaimPastTheOwnerGoneGrace()
    {
        // Arrange
        var listener = Listen(out var port);
        await using var exit = await Exit.StartAsync(new LoopbackReachability(), port);
        using (listener)
        {
            using var first = await exit.MarkReadyAsync();
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        // Act
        using var second = await exit.MarkReadyAsync();
        exit.PassOwnerGoneGrace();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.True(await exit.IsEnabledAsync());
        Assert.False(await exit.IsReadyAsync());
    }

    private static TcpListener Listen(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static int ClosedPort()
    {
        using var listener = Listen(out var port);
        return port;
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("error").GetString();
    }

    private sealed class ScriptedReachability(Func<VpnExitEndpoint, Task<bool>> answer) : IVpnExitReachabilityProbe
    {
        public List<VpnExitEndpoint> Asked { get; } = [];

        public Task<bool> CanConnectAsync(VpnExitEndpoint exit, CancellationToken cancellationToken)
        {
            Asked.Add(exit);
            return answer(exit);
        }
    }

    private sealed class LoopbackReachability : IVpnExitReachabilityProbe
    {
        private readonly TcpVpnExitReachabilityProbe _tcp = new();

        public Task<bool> CanConnectAsync(VpnExitEndpoint exit, CancellationToken cancellationToken) =>
            _tcp.CanConnectAsync(exit with { Host = "127.0.0.1" }, cancellationToken);
    }

    /// <summary>A clock that only moves when a test moves it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks = TimeSpan.TicksPerHour;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>The real host with an enabled claim and the owner's tunnel open, not yet marked ready.</summary>
    private sealed class Exit : IAsyncDisposable
    {
        private WebApplicationFactory<Program> _factory = null!;
        private HttpClient _client = null!;
        private WebSocket? _tunnel;
        private string _token = "";
        private readonly ManualClock _clock = new();

        public static async Task<Exit> StartAsync(IVpnExitReachabilityProbe probe, int listenPort)
        {
            var exit = new Exit();
            exit._factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder =>
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnExitReachabilityProbe>();
                    services.AddSingleton(probe);
                    services.AddSingleton<TimeProvider>(exit._clock);
                }));
            exit._client = exit._factory.CreateClient();
            var conf = $"""
                [Interface]
                PrivateKey = {Convert.ToBase64String(new byte[32])}
                Address = 10.64.0.2/32
                DNS = 100.64.0.0

                [Peer]
                PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
                AllowedIPs = 0.0.0.0/0,::0/0
                Endpoint = 192.0.2.10:51820
                """;
            using var put = await exit._client.PutAsJsonAsync("/vpn/profile?takeover=true", new { conf });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            await exit.EnableAsync(listenPort);

            var sockets = exit._factory.Server.CreateWebSocketClient();
            sockets.ConfigureRequest = request => request.Headers["X-Vardy-Connection"] = Owner;
            var uri = new UriBuilder(exit._factory.Server.BaseAddress) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            exit._tunnel = await sockets.ConnectAsync(uri, limit.Token);
            return exit;
        }

        public async Task EnableAsync(int listenPort)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/enable")
            {
                Content = JsonContent.Create(new { listenHost = ListenHost, listenPort })
            };
            // With the claim's own token a second enable moves the claim's address and keeps the token.
            if (_token.Length > 0)
                request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, _token);
            using var enable = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            using var body = JsonDocument.Parse(await enable.Content.ReadAsStringAsync());
            _token = body.RootElement.GetProperty("tunnelToken").GetString()!;
        }

        public async Task<HttpResponseMessage> MarkReadyAsync(bool ready = true, string? token = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready") { Content = JsonContent.Create(new { ready }) };
            request.Headers.TryAddWithoutValidation("X-Vardy-Connection", Owner);
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token ?? _token);
            return await _client.SendAsync(request);
        }

        public async Task<HttpResponseMessage> PlayAsWatcherAsync()
        {
            using var request = RealHostVpnFixture.Request(HttpMethod.Get, "/play/https%3A%2F%2Fstreams.example.test%2Flive", Watcher);
            return await _client.SendAsync(request);
        }

        public Task<bool> IsReadyAsync() => StatusAsync("exitReady");

        public Task<bool> IsEnabledAsync() => StatusAsync("enabled");

        /// <summary>Runs the service's own stale-claim sweep before and after the grace has passed on its clock.</summary>
        public void PassOwnerGoneGrace()
        {
            var session = _factory.Services.GetRequiredService<VpnSession>();
            session.SweepStaleClaim();
            _clock.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
            session.SweepStaleClaim();
        }

        private async Task<bool> StatusAsync(string name)
        {
            using var body = JsonDocument.Parse(await _client.GetStringAsync("/vpn"));
            return body.RootElement.GetProperty(name).GetBoolean();
        }

        public ValueTask DisposeAsync()
        {
            _tunnel?.Dispose();
            return _factory.DisposeAsync();
        }
    }
}
