using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The one real-host VPN setup the route tests share: the real host with a stubbed egress probe, a sample profile imported, the VPN
/// enabled, a <c>/vpn/tunnel</c> socket open and the connection marked ready (local-service #59).
/// </summary>
internal static class RealHostVpnFixture
{
    public const string GenericEndpoint = "192.0.2.10:51820";

    private static string SampleConf(string endpoint) => $"""
        [Interface]
        # Device: Blue Heron
        PrivateKey = {Convert.ToBase64String(new byte[32])}
        Address = 10.64.0.2/32
        DNS = 100.64.0.0

        [Peer]
        PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
        AllowedIPs = 0.0.0.0/0,::0/0
        Endpoint = {endpoint}
        """;

    /// <summary>The real host with a real VPN tunnel for <paramref name="connection"/>, answering the egress probes with <paramref name="probe"/>.</summary>
    public static async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, WebSocket Socket, ListLoggerProvider Log)> StartAsync(
        string connection,
        IVpnSelfTestProbe probe,
        IPluginHost? plugins = null,
        string endpoint = GenericEndpoint,
        Action<IServiceCollection>? services = null,
        Action<string>? enabled = null,
        string? carrierFeatures = null)
    {
        var log = new ListLoggerProvider();
        var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder =>
        {
            // Debug lines too: the client-abort answer is a Debug line, which tests wait on instead of polling.
            builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddFilter(null, LogLevel.Debug));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IVpnSelfTestProbe>();
                services.AddSingleton<IVpnSelfTestProbe>(probe);
                if (plugins is not null)
                {
                    services.RemoveAll<IPluginHost>();
                    services.AddSingleton(plugins);
                }

                var readiness = new BrowserReadiness();
                readiness.Set(BrowserState.Ready);
                services.RemoveAll<BrowserReadiness>();
                services.AddSingleton(readiness);
                // Only the capturing provider: the Windows event log provider is disposed with the host and throws on a late line.
                services.RemoveAll<ILoggerProvider>();
                services.AddSingleton<ILoggerProvider>(log);
            });
            if (services is not null)
            {
                builder.ConfigureTestServices(services);
            }
        });
        var client = factory.CreateClient();
        using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(endpoint) });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = "192.168.55.20", listenPort = 48732 });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString()!;
        enabled?.Invoke(token);

        var ws = factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = request =>
        {
            request.Headers["X-Vardy-Connection"] = connection;
            request.Headers[VpnSession.TunnelTokenHeader] = token;
            if (carrierFeatures is not null)
            {
                request.Headers["X-Vardy-Carrier-Features"] = carrierFeatures;
            }
        };
        using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var socket = await ws.ConnectAsync(new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri, connectCts.Token);

        using var ready = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
        ready.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        ready.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
        ready.Content = JsonContent.Create(new { ready = true });
        using var readyResponse = await client.SendAsync(ready);
        Assert.Equal(HttpStatusCode.OK, readyResponse.StatusCode);
        return (factory, client, socket, log);
    }

    /// <summary>A request that asks to go out through <paramref name="connection"/>'s VPN.</summary>
    public static HttpRequestMessage Request(HttpMethod method, string path, string connection, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "1");
        return request;
    }
}
