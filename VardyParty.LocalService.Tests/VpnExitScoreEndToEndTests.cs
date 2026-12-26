using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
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
    private const string PlayPath = "/play/https%3A%2F%2Fexample.test%2Fpage";

    private sealed class Plugins(string? url) : IPluginHost
    {
        public object? Find(IServiceProvider services, string operation) => new();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy) => new MemoryStream();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) =>
            Task.FromResult<object>(new { StatusCode = url is null ? 404 : 200, Url = url, Error = (string?)null });

        public async IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    /// <summary>Plays the exit device: answers every <c>open</c> frame with opened or open-failed.</summary>
    private static async Task AnswerOpensAsync(WebSocket socket, int opens, bool succeed)
    {
        var buffer = new byte[4096];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (opens > 0)
        {
            var received = await socket.ReceiveAsync(buffer, timeout.Token);
            if (received.MessageType != WebSocketMessageType.Text)
            {
                continue;
            }

            var frame = JsonDocument.Parse(buffer.AsMemory(0, received.Count)).RootElement;
            if (frame.GetProperty("t").GetString() != "open")
            {
                continue;
            }

            var reply = JsonSerializer.SerializeToUtf8Bytes(new { t = succeed ? "opened" : "open-failed", id = frame.GetProperty("id").GetInt32() });
            await socket.SendAsync(reply, WebSocketMessageType.Text, true, timeout.Token);
            opens--;
        }
    }

    private static async Task ConnectThroughAsync(PopConnectProxy proxy, WebSocket exit, bool succeed)
    {
        var answering = AnswerOpensAsync(exit, 1, succeed);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(proxy.ProxyUrl).Port);
        var network = client.GetStream();
        await network.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {Host}:443 HTTP/1.1\r\nHost: {Host}:443\r\n\r\n"));
        var response = new byte[256];
        var read = await network.ReadAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Contains(succeed ? " 200 " : " 502 ", Encoding.ASCII.GetString(response, 0, read));
        await answering;
    }

    [Theory]
    [InlineData("https://cdn.example.test/live.m3u8", 1)]
    [InlineData(null, 0)]
    public async Task APlayThroughTheExit_IsScoredAndLoggedAgainstItsServer(string? url, int resolved)
    {
        // Arrange
        var connection = "viewer-score-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, log) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), new Plugins(url));
        await using var _ = factory;
        using var __ = socket;
        using var request = RealHostVpnFixture.Request(HttpMethod.Get, PlayPath, connection);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        using var vpn = JsonDocument.Parse(await client.GetStringAsync("/vpn"));

        // Assert
        var score = Assert.Single(vpn.RootElement.GetProperty("exitScores").EnumerateArray());
        Assert.Equal(RealHostVpnFixture.GenericEndpoint, score.GetProperty("server").GetString());
        Assert.True(score.GetProperty("current").GetBoolean());
        Assert.Equal(1, score.GetProperty("resolves").GetInt32());
        Assert.Equal(resolved, score.GetProperty("resolved").GetInt32());
        Assert.Contains(log.Snapshot(), e => e.Message.Contains("/play response") && e.Message.Contains("exit=" + RealHostVpnFixture.GenericEndpoint));
    }

    [Fact]
    public async Task AHostTheExitRefuses_ThatAnotherServerOpened_IsReportedByVpn()
    {
        // Arrange
        var connection = "viewer-blocked-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe());
        await using var _ = factory;
        using var __ = socket;
        var hub = factory.Services.GetRequiredService<VpnTunnelHub>();
        await using (var other = hub.CreateProxy(connection, OtherServer))
        {
            await ConnectThroughAsync(other, socket, succeed: true);
        }

        // Act
        await using (var current = hub.CreateProxy(connection, RealHostVpnFixture.GenericEndpoint))
        {
            for (var i = 0; i < VpnExitScoreBoard.BlockedAfterFailures; i++)
            {
                await ConnectThroughAsync(current, socket, succeed: false);
            }
        }

        using var vpn = JsonDocument.Parse(await client.GetStringAsync("/vpn"));

        // Assert
        var score = vpn.RootElement.GetProperty("exitScores").EnumerateArray()
            .Single(s => s.GetProperty("server").GetString() == RealHostVpnFixture.GenericEndpoint);
        Assert.Equal(Host, Assert.Single(score.GetProperty("blockedHosts").EnumerateArray()).GetString());
    }
}
