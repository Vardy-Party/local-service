using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 47: the VPN egress check of /play and /v2 used to run outside the route's try, so a stop or a client that left during it
/// threw past the cancellation decision and leaked the VPN proxy. Program.cs now runs the check through
/// <see cref="VpnEgressStep.VerifyOrEndAsync"/> on both routes, and so do the routes below. Pinned: the helper itself, the 503 / quiet 499 /
/// refusal answers, the proxy being disposed on every way out, and the real host (real routes, real egress guard, a hanging probe).
/// Not pinned: that Program.cs passes the proxy it opened and its own egress delegate to the helper (a two-line call per route, covered
/// only by the real-host tests below, which would fail if either route skipped it).
/// </summary>
[Collection(nameof(ClosedPortCollection))]
public sealed class VpnEgressStepTests
{
    internal sealed class FakeProxy : IAsyncDisposable
    {
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public bool ThrowOnDispose;
        public Task Disposed => _disposed.Task;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref Disposals);
            _disposed.TrySetResult();
            return ThrowOnDispose ? throw new IOException("proxy dispose failed") : ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    private static VpnEgressCheck Check(bool verified, string? reason = null, string? error = null) =>
        new(verified, "198.51.100.7", null, null, null, null, null, null, null, null, error, DateTimeOffset.UnixEpoch, Reason: reason);

    private static Task<IResult?> RunAsync(FakeProxy? proxy, Func<Task<VpnEgressCheck>> verify, FakeLifetime lifetime, CancellationToken ct) =>
        VpnEgressStep.VerifyOrEndAsync(proxy, verify, new DefaultHttpContext(), lifetime, ct, new ListLoggerProvider().CreateLogger("t"), new VpnEgressStep.Request("/play", "c1", "203.0.113.9"));

    // Unit
    [Fact]
    public async Task NoProxy_ReturnsNullAndNeverRunsTheCheck()
    {
        // Arrange
        var ran = false;

        // Act
        var result = await RunAsync(null, () => { ran = true; return Task.FromResult(Check(true)); }, new FakeLifetime(), CancellationToken.None);

        // Assert
        Assert.Null(result);
        Assert.False(ran);
    }

    [Fact]
    public async Task VerifiedEgress_ReturnsNull_AndLeavesTheProxyToTheCaller()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var result = await RunAsync(proxy, () => Task.FromResult(Check(true)), new FakeLifetime(), CancellationToken.None);

        // Assert
        Assert.Null(result);
        Assert.Equal(0, proxy.Disposals);
    }

    [Fact]
    public async Task RefusedEgress_Answers503_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var result = await RunAsync(proxy, () => Task.FromResult(Check(false, "egress-unverified", "no echo")), new FakeLifetime(), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task CheckCancelledByAStop_Answers503_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();
        var lifetime = new FakeLifetime();
        using var requestAborted = new CancellationTokenSource();

        // Act
        var result = await RunAsync(proxy, () => { lifetime.StopApplication(); requestAborted.Cancel(); throw new OperationCanceledException(requestAborted.Token); }, lifetime, requestAborted.Token);

        // Assert
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task CheckCancelledByTheClient_Answers499_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();
        using var requestAborted = new CancellationTokenSource();

        // Act
        var result = await RunAsync(proxy, () => { requestAborted.Cancel(); throw new OperationCanceledException(requestAborted.Token); }, new FakeLifetime(), requestAborted.Token);

        // Assert
        Assert.Equal(RequestCancellation.ClientClosedStatus, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task ADisposeThatThrows_DoesNotMaskTheClientAbortAnswer_AndIsLoggedAsAWarning()
    {
        // Arrange
        var proxy = new FakeProxy { ThrowOnDispose = true };
        var log = new ListLoggerProvider();
        using var requestAborted = new CancellationTokenSource();

        // Act
        var result = await VpnEgressStep.VerifyOrEndAsync(
            proxy, () => { requestAborted.Cancel(); throw new OperationCanceledException(requestAborted.Token); }, new DefaultHttpContext(), new FakeLifetime(),
            requestAborted.Token, log.CreateLogger("t"), new VpnEgressStep.Request("/play", "c1", "203.0.113.9"));

        // Assert
        Assert.Equal(RequestCancellation.ClientClosedStatus, (result as IStatusCodeHttpResult)?.StatusCode);
        Assert.Equal(1, proxy.Disposals);
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Warning && l.Error is IOException);
    }

    [Fact]
    public async Task CheckThatFailsForAnotherReason_IsRethrown_AfterTheProxyIsDisposedOnce()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var run = () => RunAsync(proxy, () => throw new InvalidOperationException("guard blew up"), new FakeLifetime(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<InvalidOperationException>(run);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task CancellationThatNeitherAStopNorTheClientCaused_IsRethrown_AfterTheProxyIsDisposedOnce()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var run = () => RunAsync(proxy, () => throw new OperationCanceledException("a probe-internal timeout"), new FakeLifetime(), CancellationToken.None);

        // Assert
        await Assert.ThrowsAsync<OperationCanceledException>(run);
        Assert.Equal(1, proxy.Disposals);
    }

    // Business rule: the helper behind a real route, for both routes
    private sealed class RouteState
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly FakeProxy Proxy = new();
        public int RouteContinued;
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, RouteState State)> StartAsync(Func<CancellationToken, Task<VpnEgressCheck>> verify)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new ListLoggerProvider();
        var state = new RouteState();
        builder.Logging.ClearProviders();
        builder.Configuration["Logging:LogLevel:Default"] = "Debug";
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        var app = builder.Build();
        app.UseMiddleware<ShutdownAbortMiddleware>();
        foreach (var route in new[] { "/play", "/v2" })
        {
            app.MapGet(route, async (HttpContext http, ILogger<VpnEgressStepTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
            {
                try
                {
                    if (await VpnEgressStep.VerifyOrEndAsync(
                            state.Proxy, async () => { state.Entered.TrySetResult(); return await verify(ct); },
                            http, lifetime, ct, logger, new VpnEgressStep.Request(route, "c1", "203.0.113.9")) is { } ended)
                    {
                        return ended;
                    }

                    Interlocked.Increment(ref state.RouteContinued);
                    return Results.Ok();
                }
                finally
                {
                    state.Finished.TrySetResult();
                }
            });
        }

        await app.StartAsync();
        return (app, log, state);
    }

    private static async Task<VpnEgressCheck> HangAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("unreachable");
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task RefusedEgress_Answers503WithTheReasonAndDetail_DisposesTheProxy_AndTheRouteDoesNotContinue(string route)
    {
        // Arrange
        var (app, _, state) = await StartAsync(_ => Task.FromResult(Check(false, "egress-unverified", "no echo came back")));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(route);

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("vpn egress not verified", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("egress-unverified", body.RootElement.GetProperty("reason").GetString());
        Assert.Equal("no echo came back", body.RootElement.GetProperty("detail").GetString());
        Assert.Equal(1, state.Proxy.Disposals);
        Assert.Equal(0, state.RouteContinued);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task VerifiedEgress_LetsTheRouteContinue_WithTheProxyStillOpen(string route)
    {
        // Arrange
        var (app, _, state) = await StartAsync(_ => Task.FromResult(Check(true)));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(route);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, state.RouteContinued);
        Assert.Equal(0, state.Proxy.Disposals);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task StopDuringTheEgressCheck_Answers503_WithOneWarning_NoFailureLine_AndDisposesTheProxy(string route)
    {
        // Arrange
        var (app, log, state) = await StartAsync(HangAsync);
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync(route);
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("service stopping", body.RootElement.GetProperty("error").GetString());
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        Assert.Equal(1, state.Proxy.Disposals);
        Assert.Equal(0, state.RouteContinued);
        var lines = log.Snapshot();
        Assert.Single(lines, l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task ClientAbortDuringTheEgressCheck_EndsQuietlyWith499_AndDisposesTheProxy(string route)
    {
        // Arrange
        var (app, log, state) = await StartAsync(HangAsync);
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync(route, cancel.Token);
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(1, state.Proxy.Disposals);
        Assert.Equal(0, state.RouteContinued);
        var lines = log.Snapshot();
        Assert.Contains(lines, l => l.Level == LogLevel.Debug && l.Message.Contains("client went away", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Warning);
    }

    // E2E: the real host, real routes and real egress guard, a hanging egress probe, the real loopback proxy
    private static async Task<bool> ProxyIsClosedAsync(Uri proxyUrl)
    {
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, proxyUrl.Port).WaitAsync(TimeSpan.FromSeconds(5));
            return false;
        }
        catch (SocketException)
        {
            return true;
        }
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test%2Fpage", "GET")]
    [InlineData("/v2", "POST")]
    public async Task RealEndpoint_ClientAbortInTheEgressCheck_EndsQuietly_AndClosesTheVpnProxy(string path, string method)
    {
        // Arrange
        var connection = "viewer-abort-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, probe, log) = await ShutdownAbortTests.StartRealHostAsync(connection);
        await using var _ = factory;
        using var __ = socket;
        using var content = path == "/v2" ? System.Net.Http.Json.JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var request = RealHostVpnFixture.Request(new HttpMethod(method), path, connection, content);
        using var cancel = new CancellationTokenSource();
        var inFlight = client.SendAsync(request, cancel.Token);
        await probe.Entered.WaitAsync(TimeSpan.FromSeconds(15));
        var openWhileChecking = !await ProxyIsClosedAsync(probe.ProxyUrl!);

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
        // The client is gone, so there is no response to wait for: the proxy is disposed before RequestCancellation.End logs
        // "client went away", so that Debug line is the completion signal; the port is checked once after it.
        var route = path.StartsWith("/play", StringComparison.Ordinal) ? "/play" : "/v2";
        await log.WaitForLineAsync(l => l.Level == LogLevel.Debug && l.Message.Contains(route + " for ", StringComparison.Ordinal)
            && l.Message.Contains("client went away", StringComparison.Ordinal)).WaitAsync(TimeSpan.FromSeconds(15));
        var closedAfterEnd = await ProxyIsClosedAsync(probe.ProxyUrl!);

        // Assert
        Assert.True(openWhileChecking);
        Assert.True(closedAfterEnd);
        var lines = log.Snapshot();
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
        Assert.DoesNotContain(lines, l => l.Message.Contains("service is stopping", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test%2Fpage", "GET")]
    [InlineData("/v2", "POST")]
    public async Task RealEndpoint_StopInTheEgressCheck_Answers503_AndClosesTheVpnProxyBeforeAnswering(string path, string method)
    {
        // Arrange
        var connection = "viewer-stop-proxy-" + Guid.NewGuid().ToString("N");
        var (factory, client, socket, probe, log) = await ShutdownAbortTests.StartRealHostAsync(connection);
        await using var _ = factory;
        using var __ = socket;
        using var content = path == "/v2" ? System.Net.Http.Json.JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var request = RealHostVpnFixture.Request(new HttpMethod(method), path, connection, content);
        var inFlight = client.SendAsync(request);
        await probe.Entered.WaitAsync(TimeSpan.FromSeconds(15));

        // Act
        factory.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        using var response = await inFlight.WaitAsync(TimeSpan.FromSeconds(15));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(await ProxyIsClosedAsync(probe.ProxyUrl!));
        // The answer comes from RequestCancellation.End (it names the route and the caller), not from ShutdownAbortMiddleware (which names the method and path).
        var route = path.StartsWith("/play", StringComparison.Ordinal) ? "/play" : "/v2";
        var stopWarnings = log.Snapshot().Where(l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal)).Select(l => l.Message).ToList();
        Assert.Single(stopWarnings, m => m.Contains("] " + route + " for ", StringComparison.Ordinal));
        Assert.DoesNotContain(stopWarnings, m => m.StartsWith(method + " " + route, StringComparison.Ordinal));
    }
}
