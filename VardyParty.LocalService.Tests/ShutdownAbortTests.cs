using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Issue 38: a stop must end in-flight /play and /v2 requests at once, inside the 12 s systemd stop timeout.</summary>
public sealed class ShutdownAbortTests
{
    private static async Task<(WebApplication App, ListLoggerProvider Log)> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new ListLoggerProvider();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        var app = builder.Build();
        app.UseMiddleware<ShutdownAbortMiddleware>();
        map(app);
        await app.StartAsync();
        return (app, log);
    }

    // Unit
    [Fact]
    public void HostShutdownTimeout_IsBelowTheSystemdStopTimeout()
    {
        // Arrange
        var systemdStopTimeout = TimeSpan.FromSeconds(12);

        // Act
        var timeout = ShutdownAbortMiddleware.HostShutdownTimeout;

        // Assert
        Assert.True(timeout > TimeSpan.Zero);
        Assert.True(timeout < systemdStopTimeout);
    }

    [Fact]
    public async Task RequestAborted_TripsWhenTheServiceStops()
    {
        // Arrange
        var seen = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, _) = await StartAsync(a => a.MapGet("/probe", (HttpContext context) =>
        {
            seen.TrySetResult(context.RequestAborted);
            return Task.Delay(Timeout.Infinite, context.RequestAborted);
        }));
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync("/probe");
        var token = await seen.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        var before = token.IsCancellationRequested;
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.False(before);
        Assert.True(token.IsCancellationRequested);
    }

    // Business rule
    [Fact]
    public async Task InFlightRequest_WhenTheServiceStops_Ends503WithTheServiceStoppingBodyAndOneWarningWithoutAStackTrace()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log) = await StartAsync(a => a.MapGet("/hang", async (CancellationToken ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
            return Results.Ok();
        }));
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync("/hang");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("service stopping", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var lines = log.Snapshot();
        var warning = Assert.Single(lines, l => l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Null(warning.Error);
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task InFlightStream_WhenTheServiceStopsAfterTheFirstChunk_IsResetNotEndedAsComplete()
    {
        // Arrange
        var firstChunkWritten = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, _) = await StartAsync(a => a.MapGet("/stream", async (HttpContext context, CancellationToken ct) =>
        {
            await context.Response.WriteAsync("first\n", ct);
            await context.Response.Body.FlushAsync(ct);
            firstChunkWritten.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        }));
        await using var _ = app;
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/stream", HttpCompletionOption.ResponseHeadersRead);
        await firstChunkWritten.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[64];
        var first = await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        var read = async () =>
        {
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        };

        // Assert
        Assert.True(first > 0);
        await Assert.ThrowsAnyAsync<Exception>(() => read().WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task InFlightRequest_WhenTheClientGoesAwayAndTheServiceIsNotStopping_IsNotReportedAsAStop()
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log) = await StartAsync(a => a.MapGet("/hang", async (CancellationToken ct) =>
        {
            try
            {
                started.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
            }
            finally
            {
                handlerDone.TrySetResult();
            }

            return Results.Ok();
        }));
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync("/hang", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await handlerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await app.StopAsync();

        // Assert
        Assert.DoesNotContain(log.Snapshot(), l => l.Message.Contains("service is stopping", StringComparison.Ordinal));
    }

    // E2E: the real host, with a request held in the real egress check
    internal sealed class HangingProbe : IVpnSelfTestProbe
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        /// <summary>The loopback VPN proxy the request handed to the egress check, so a test can see whether it was closed.</summary>
        public Uri? ProxyUrl { get; private set; }

        public async Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                return new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL");
            }

            ProxyUrl = proxyUrl;
            _entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private static string SampleConf() => $"""
        [Interface]
        # Device: Blue Heron
        PrivateKey = {Convert.ToBase64String(new byte[32])}
        Address = 10.64.0.2/32
        DNS = 100.64.0.0

        [Peer]
        PublicKey = {Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray())}
        AllowedIPs = 0.0.0.0/0,::0/0
        Endpoint = 192.0.2.10:51820
        """;

    internal static async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, WebSocket Socket, HangingProbe Probe, ListLoggerProvider Log)> StartRealHostAsync(string connection)
    {
        var probe = new HangingProbe();
        var (factory, client, socket, log) = await StartRealHostAsync(connection, probe);
        return (factory, client, socket, probe, log);
    }

    /// <summary>The real host with a real VPN tunnel for <paramref name="connection"/>, answering the egress probes with <paramref name="probe"/>.</summary>
    internal static async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, WebSocket Socket, ListLoggerProvider Log)> StartRealHostAsync(string connection, IVpnSelfTestProbe probe, IPluginHost? plugins = null)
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
        });
        var client = factory.CreateClient();
        using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf() });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = "192.168.55.20", listenPort = 48732 });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString()!;

        var ws = factory.Server.CreateWebSocketClient();
        ws.ConfigureRequest = request =>
        {
            request.Headers["X-Vardy-Connection"] = connection;
            request.Headers[VpnSession.TunnelTokenHeader] = token;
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

    internal static HttpRequestMessage VpnRequest(HttpMethod method, string path, string connection, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "1");
        return request;
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test%2Fpage", "GET")]
    [InlineData("/v2", "POST")]
    [InlineData("/vpn/self-test", "POST")]
    public async Task RealEndpoint_HeldInTheEgressCheck_AnswersServiceStoppingWithOneWarningAndNoFailLine(string path, string method)
    {
        // Arrange
        var connection = "viewer-stop-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, probe, log) = await StartRealHostAsync(connection);
        await using var _ = factory;
        using var __ = socket;
        using var content = method == "POST" && path == "/v2" ? JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var request = VpnRequest(new HttpMethod(method), path, connection, content);
        var inFlight = client.SendAsync(request);
        await probe.Entered.WaitAsync(TimeSpan.FromSeconds(15));

        // Act
        factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        using var response = await inFlight.WaitAsync(TimeSpan.FromSeconds(15));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("service stopping", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var lines = log.Snapshot();
        Assert.Contains(lines, l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error && l.Message.Contains("failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RealHost_StopWithARequestInFlight_CompletesWithinTheHostShutdownTimeout()
    {
        // Arrange
        var connection = "viewer-host-stop-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, probe, _) = await StartRealHostAsync(connection);
        await using var _ = factory;
        using var __ = socket;
        using var request = VpnRequest(HttpMethod.Post, "/vpn/self-test", connection);
        var inFlight = client.SendAsync(request);
        await probe.Entered.WaitAsync(TimeSpan.FromSeconds(15));
        var host = factory.Services.GetRequiredService<IHost>();
        var configuredTimeout = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value.ShutdownTimeout;

        // Act
        var stop = host.StopAsync();
        var finished = await Task.WhenAny(stop, Task.Delay(ShutdownAbortMiddleware.HostShutdownTimeout + TimeSpan.FromSeconds(10)));
        using var response = await inFlight.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Same(stop, finished);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ShutdownAbortMiddleware.HostShutdownTimeout, configuredTimeout);
    }
}