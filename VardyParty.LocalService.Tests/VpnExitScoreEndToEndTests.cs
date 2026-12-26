using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Per-exit scoring through the real host, its tunnel socket and <c>GET /vpn</c> (local-service #92, step 1).</summary>
public sealed class VpnExitScoreEndToEndTests
{
    private const string OtherServer = "192.0.2.20:51820";
    private const string Host = "streams.example.test";
    private const string Playlist = "https://cdn.example.test/live.m3u8";
    private const string PageUrl = "https://example.test/page";
    private const string PlayPath = "/play/https%3A%2F%2Fexample.test%2Fpage";

    /// <summary>What the scripted plugin does once it has yielded its events.</summary>
    public enum Then
    {
        End,
        Throw,
        WaitForTheClientToLeave,
    }

    private sealed class Plugins(string? url = null, object[]? events = null, Then then = Then.End) : IPluginHost
    {
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? Find(IServiceProvider services, string operation) => new();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy) => new MemoryStream();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) =>
            then == Then.Throw
                ? throw new InvalidOperationException("fictional plugin fault")
                : Task.FromResult<object>(new { StatusCode = url is null ? 404 : 200, Url = url, Error = (string?)null });

        public async IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var ev in events ?? [])
            {
                yield return ev;
            }

            if (then == Then.Throw)
            {
                throw new InvalidOperationException("fictional plugin fault");
            }

            if (then == Then.WaitForTheClientToLeave)
            {
                Waiting.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
        }
    }

    private static object Chip() => new { Type = "chip", Url = Playlist };

    private static async Task<(string Kind, int Id)> ReadFrameAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        while (true)
        {
            var received = await socket.ReceiveAsync(buffer, cancellationToken);
            if (received.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            var frame = JsonDocument.Parse(buffer.AsMemory(0, received.Count)).RootElement;
            return (frame.GetProperty("t").GetString()!, frame.GetProperty("id").GetInt32());
        }
    }

    /// <summary>
    /// Sends one CONNECT through <paramref name="proxy"/>, lets <paramref name="exitDevice"/> act on the <c>open</c> frame as the exit
    /// device would, and returns the proxy's status line.
    /// </summary>
    private static async Task<string> ConnectThroughAsync(PopConnectProxy proxy, WebSocket exit, Func<int, CancellationToken, Task> exitDevice)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(proxy.ProxyUrl).Port, timeout.Token);
        var network = client.GetStream();
        await network.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {Host}:443 HTTP/1.1\r\nHost: {Host}:443\r\n\r\n"), timeout.Token);
        (string Kind, int Id) open;
        do
        {
            open = await ReadFrameAsync(exit, timeout.Token);
        }
        while (open.Kind != "open");

        await exitDevice(open.Id, timeout.Token);
        var response = new byte[256];
        var read = await network.ReadAsync(response, timeout.Token);
        return Encoding.ASCII.GetString(response, 0, read);
    }

    private static Func<int, CancellationToken, Task> Answer(WebSocket exit, object frame) => (_, cancellationToken) =>
        exit.SendAsync(JsonSerializer.SerializeToUtf8Bytes(frame), WebSocketMessageType.Text, true, cancellationToken);

    private static async Task<string> OpenedAsync(PopConnectProxy proxy, WebSocket exit) =>
        await ConnectThroughAsync(proxy, exit, (id, ct) => Answer(exit, new { t = "opened", id })(id, ct));

    private static async Task<string> FailedAsync(PopConnectProxy proxy, WebSocket exit, string? reason) =>
        await ConnectThroughAsync(proxy, exit, (id, ct) => Answer(
            exit,
            reason is null ? new { t = "open-failed", id } : (object)new { t = "open-failed", id, reason })(id, ct));

    private static async Task<JsonElement[]> ExitScoresAsync(HttpClient client)
    {
        using var vpn = JsonDocument.Parse(await client.GetStringAsync("/vpn"));
        return vpn.RootElement.GetProperty("exitScores").EnumerateArray().Select(score => score.Clone()).ToArray();
    }

    private static string?[] BlockedHosts(JsonElement[] scores, string server) =>
        scores.Single(score => score.GetProperty("server").GetString() == server)
            .GetProperty("blockedHosts").EnumerateArray().Select(host => host.GetString()).ToArray();

    private static (int Resolves, int Resolved) Counts(JsonElement score) =>
        (score.GetProperty("resolves").GetInt32(), score.GetProperty("resolved").GetInt32());

    private static void AssertLogged(ListLoggerProvider log, string line) =>
        Assert.Contains(log.Snapshot(), e => e.Message.Contains(line) && e.Message.Contains("exit=" + RealHostVpnFixture.GenericEndpoint));

    private static HttpRequestMessage V2Request(string connection, bool listOnly = false) =>
        RealHostVpnFixture.Request(HttpMethod.Post, "/v2", connection, JsonContent.Create(new { pageUrl = PageUrl, listOnly }));

    [Theory]
    [InlineData(Playlist, Then.End, 1, "/play response")]
    [InlineData(null, Then.End, 0, "/play response")]
    [InlineData(null, Then.Throw, 0, "/play failed")]
    public async Task APlayThroughTheExit_IsScoredAndLoggedAgainstItsServer(string? url, Then then, int resolved, string line)
    {
        // Arrange
        var connection = "viewer-score-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), new Plugins(url, then: then));
        await using var _ = factory;
        using var __ = socket;
        using var request = RealHostVpnFixture.Request(HttpMethod.Get, PlayPath, connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        var scores = await ExitScoresAsync(client);

        // Assert
        var score = Assert.Single(scores);
        Assert.Equal(RealHostVpnFixture.GenericEndpoint, score.GetProperty("server").GetString());
        Assert.True(score.GetProperty("current").GetBoolean());
        Assert.Equal((1, resolved), Counts(score));
        AssertLogged(log, "/play request");
        AssertLogged(log, line);
    }

    [Fact]
    public async Task WithTheVpnOff_NoScoredServerIsCurrent()
    {
        // Arrange
        var connection = "viewer-off-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe());
        await using var _ = factory;
        using var __ = socket;
        factory.Services.GetRequiredService<VpnExitScoreBoard>().RecordResolve(RealHostVpnFixture.GenericEndpoint, resolved: true);

        // Act
        using var disable = await client.PostAsJsonAsync("/vpn/disable", new { takeover = true });
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.False(Assert.Single(scores).GetProperty("current").GetBoolean());
    }

    [Theory]
    [InlineData(true, Then.End, 1, "/v2 streamed")]
    [InlineData(false, Then.End, 0, "/v2 streamed")]
    [InlineData(true, Then.Throw, 1, "/v2 failed")]
    [InlineData(false, Then.Throw, 0, "/v2 failed")]
    public async Task AV2StreamThroughTheExit_IsScoredAndLoggedAgainstItsServer(bool sendsPlaylist, Then then, int resolved, string line)
    {
        // Arrange
        var connection = "viewer-v2-" + Guid.NewGuid().ToString("N");
        var plugins = new Plugins(events: sendsPlaylist ? [Chip()] : [], then: then);
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = V2Request(connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Equal((1, resolved), Counts(Assert.Single(scores)));
        AssertLogged(log, "/v2 request");
        AssertLogged(log, line);
    }

    [Fact]
    public async Task AV2StreamEndingInAnErrorLine_IsNotResolved()
    {
        // Arrange
        var connection = "viewer-v2-error-" + Guid.NewGuid().ToString("N");
        var plugins = new Plugins(events: [new { Type = "error", StatusCode = 503, Error = "blocked" }]);
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = V2Request(connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Equal((1, 0), Counts(Assert.Single(scores)));
    }

    [Fact]
    public async Task AV2ListOnlyRequest_IsNotScored()
    {
        // Arrange
        var connection = "viewer-v2-list-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), new Plugins(events: [Chip()]));
        await using var _ = factory;
        using var __ = socket;
        using var request = V2Request(connection, listOnly: true);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(scores);
    }

    [Fact]
    public async Task AClientThatLeavesAfterItsPlaylist_StillCountsAsResolved()
    {
        // Arrange
        var connection = "viewer-v2-left-" + Guid.NewGuid().ToString("N");
        var plugins = new Plugins(events: [Chip()], then: Then.WaitForTheClientToLeave);
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = V2Request(connection);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).WaitAsync(TimeSpan.FromSeconds(30));
        await plugins.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        response.Dispose();
        var scores = await ExitScoresAsync(client);
        for (var attempt = 0; scores.Length == 0 && attempt < 600; attempt++)
        {
            await Task.Delay(50);
            scores = await ExitScoresAsync(client);
        }

        // Assert
        Assert.Equal((1, 1), Counts(Assert.Single(scores)));
    }

    [Fact]
    public async Task AClientThatLeavesBeforeAnyPlaylist_IsNotScored()
    {
        // Arrange
        var connection = "viewer-v2-gone-" + Guid.NewGuid().ToString("N");
        var plugins = new Plugins(then: Then.WaitForTheClientToLeave);
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = V2Request(connection);
        using var leave = new CancellationTokenSource();
        var sending = client.SendAsync(request, leave.Token);
        await plugins.Waiting.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        leave.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending);
        for (var attempt = 0; !log.Snapshot().Any(e => e.Message.Contains("the client went away")) && attempt < 600; attempt++)
        {
            await Task.Delay(50);
        }

        // The route's cleanup, where a score would be recorded, runs straight after that line.
        await Task.Delay(250);
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("the client went away"));
        Assert.Empty(scores);
    }

    [Theory]
    [InlineData("refused", true)]
    [InlineData("timeout", true)]
    [InlineData("no-route", true)]
    [InlineData("dns", true)]
    [InlineData(null, false)]
    [InlineData("something else", false)]
    public async Task OnlyADialTheExitReports_IsHeldAgainstItsServer(string? reason, bool blocked)
    {
        // Arrange
        var connection = "viewer-blocked-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe());
        await using var _ = factory;
        using var __ = socket;
        var hub = factory.Services.GetRequiredService<VpnTunnelHub>();
        await using (var other = hub.CreateProxy(connection, OtherServer))
        {
            Assert.Contains(" 200 ", await OpenedAsync(other, socket));
        }

        // Act
        await using (var current = hub.CreateProxy(connection, RealHostVpnFixture.GenericEndpoint))
        {
            for (var i = 0; i < VpnExitScoreBoard.BlockedAfterFailures; i++)
            {
                Assert.Contains(" 502 ", await FailedAsync(current, socket, reason));
            }
        }

        var scores = await ExitScoresAsync(client);

        // Assert
        var hosts = scores.Any(score => score.GetProperty("server").GetString() == RealHostVpnFixture.GenericEndpoint)
            ? BlockedHosts(scores, RealHostVpnFixture.GenericEndpoint)
            : [];
        Assert.Equal(blocked ? [Host] : [], hosts);
        AssertLogged(log, "[VpnProxy] open");
    }

    [Fact]
    public async Task ATunnelThatDropsDuringAnOpen_IsNotHeldAgainstTheServer()
    {
        // Arrange
        var connection = "viewer-dropped-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe());
        await using var _ = factory;
        using var __ = socket;
        var board = factory.Services.GetRequiredService<VpnExitScoreBoard>();
        board.RecordOpen(OtherServer, Host, opened: true);
        for (var i = 0; i < VpnExitScoreBoard.BlockedAfterFailures - 1; i++)
        {
            board.RecordOpen(RealHostVpnFixture.GenericEndpoint, Host, opened: false);
        }

        await using var current = factory.Services.GetRequiredService<VpnTunnelHub>().CreateProxy(connection, RealHostVpnFixture.GenericEndpoint);

        // Act
        var status = await ConnectThroughAsync(current, socket, (_, ct) => socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, ct));
        var scores = await ExitScoresAsync(client);

        // Assert
        Assert.Contains(" 502 ", status);
        Assert.Empty(BlockedHosts(scores, RealHostVpnFixture.GenericEndpoint));
    }
}
