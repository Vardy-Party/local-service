using System.Net;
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
using FakeProxy = VardyParty.LocalService.Tests.VpnEgressStepTests.FakeProxy;
using FakeLifetime = VardyParty.LocalService.Tests.VpnEgressStepTests.FakeLifetime;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 55: after a verified egress the VPN proxy is open, but the plugin lookup (<c>StrategyPlugins.Find</c>) and the request scope
/// (<c>Begin</c>) ran before the route's try, so a throw there leaked the proxy and ended as an unhandled 500. /play and /v2 now run
/// everything after the egress through <see cref="RouteGuard"/> (/v2 through <see cref="V2ChromeWaitGate.RunGatedAsync"/> over it).
/// Pinned: the helper (a throw as the first statement of the body included), both routes' answers, the proxy and the one-resolve
/// permit on every path, and the real host. Not pinned: that Program.cs puts <c>Find</c> and <c>Begin</c> inside the body (the real-host tests
/// reach the plugin lookup, but no plugin assembly is loaded in the test host, so a throwing <c>Find</c> itself is covered by the body-throws
/// tests of the helper, not end to end).
/// </summary>
[Collection(nameof(ClosedPortCollection))]
public sealed class RouteGuardTests
{
    private static Task<IResult> RunAsync(
        FakeProxy proxy,
        Func<Task<IResult>> body,
        Func<Exception, Task<IResult>> onFailure,
        FakeLifetime lifetime,
        CancellationToken ct,
        ListLoggerProvider? log = null) =>
        RouteGuard.RunAsync("/play", new DefaultHttpContext(), lifetime, ct, (log ?? new ListLoggerProvider()).CreateLogger("t"), "c1", "203.0.113.9",
            body, onFailure, () => proxy.DisposeAsync());

    private static Task<IResult> Failure(Exception _) => Task.FromResult(Results.Json(new { error = "execution failed" }, statusCode: StatusCodes.Status500InternalServerError));

    private static int? Status(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    // Unit
    [Fact]
    public async Task ASuccessfulBody_ReturnsItsResult_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var result = await RunAsync(proxy, () => Task.FromResult(Results.Ok()), Failure, new FakeLifetime(), CancellationToken.None);

        // Assert
        Assert.Equal(StatusCodes.Status200OK, Status(result));
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task APluginLookupThatThrowsAsTheFirstStatementOfTheBody_IsAnsweredAsAFailure_AndDisposesTheProxyOnce()
    {
        // Arrange — what a throwing StrategyPlugins.Find / Begin does
        var proxy = new FakeProxy();
        Exception? seen = null;

        // Act
        var result = await RunAsync(
            proxy,
            () => throw new InvalidOperationException("plugin contract fault"),
            ex => { seen = ex; return Failure(ex); },
            new FakeLifetime(),
            CancellationToken.None);

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, Status(result));
        Assert.IsType<InvalidOperationException>(seen);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task AStopInTheBody_Answers503_WithoutTheFailureBranch_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();
        var lifetime = new FakeLifetime();
        using var aborted = new CancellationTokenSource();
        var failures = 0;

        // Act
        var result = await RunAsync(
            proxy,
            () => { lifetime.StopApplication(); aborted.Cancel(); throw new OperationCanceledException(aborted.Token); },
            ex => { failures++; return Failure(ex); },
            lifetime,
            aborted.Token);

        // Assert
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Status(result));
        Assert.Equal(0, failures);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task AClientAbortInTheBody_Answers499_WithoutTheFailureBranch_AndDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();
        using var aborted = new CancellationTokenSource();
        var failures = 0;

        // Act
        var result = await RunAsync(
            proxy,
            () => { aborted.Cancel(); throw new OperationCanceledException(aborted.Token); },
            ex => { failures++; return Failure(ex); },
            new FakeLifetime(),
            aborted.Token);

        // Assert
        Assert.Equal(RequestCancellation.ClientClosedStatus, Status(result));
        Assert.Equal(0, failures);
        Assert.Equal(1, proxy.Disposals);
    }

    [Fact]
    public async Task AFailureBranchThatThrows_StillDisposesTheProxyOnce()
    {
        // Arrange
        var proxy = new FakeProxy();

        // Act
        var run = () => RunAsync(proxy, () => throw new InvalidOperationException("first"), _ => throw new InvalidOperationException("second"), new FakeLifetime(), CancellationToken.None);

        // Assert
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(run);
        Assert.Equal("second", thrown.Message);
        Assert.Equal(1, proxy.Disposals);
    }

    // Business rule: both routes' shapes behind a real route; /v2 also holds the one-resolve permit
    private sealed class RouteState
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly FakeProxy Proxy = new();
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, RouteState State, SemaphoreSlim Gate)> StartAsync(Func<CancellationToken, Task<IResult>> body)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new ListLoggerProvider();
        var state = new RouteState();
        var gate = new SemaphoreSlim(1, 1);
        builder.Logging.ClearProviders();
        builder.Configuration["Logging:LogLevel:Default"] = "Debug";
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        var app = builder.Build();
        app.UseMiddleware<ShutdownAbortMiddleware>();
        app.MapGet("/play", async (HttpContext http, ILogger<RouteGuardTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            try
            {
                return await RouteGuard.RunAsync("/play", http, lifetime, ct, logger, "c1", "203.0.113.9",
                    async () => { state.Entered.TrySetResult(); return await body(ct); },
                    Failure, () => state.Proxy.DisposeAsync());
            }
            finally
            {
                state.Finished.TrySetResult();
            }
        });
        app.MapGet("/v2", async (HttpContext http, ILogger<RouteGuardTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            try
            {
                return await V2ChromeWaitGate.RunGatedAsync(gate, http, lifetime, ct, logger, "c1", "203.0.113.9",
                    async () => { state.Entered.TrySetResult(); return await body(ct); },
                    Failure, () => state.Proxy.DisposeAsync());
            }
            finally
            {
                state.Finished.TrySetResult();
            }
        });
        await app.StartAsync();
        return (app, log, state, gate);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task APluginLookupThatThrows_Answers500_DisposesTheProxy_AndReleasesTheOneResolvePermit(string route)
    {
        // Arrange
        var (app, _, state, gate) = await StartAsync(_ => throw new InvalidOperationException("plugin contract fault"));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(route);

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("execution failed", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(1, state.Proxy.Disposals);
        Assert.Equal(1, gate.CurrentCount);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task StopInTheBody_Answers503_DisposesTheProxy_WithOneWarningAndNoErrorLine(string route)
    {
        // Arrange
        var (app, log, state, gate) = await StartAsync(async ct => { await Task.Delay(Timeout.Infinite, ct); return Results.Ok(); });
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync(route);
        await state.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, state.Proxy.Disposals);
        Assert.Equal(1, gate.CurrentCount);
        var lines = log.Snapshot();
        Assert.Single(lines, l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
    }

    // E2E: the real host with a verified egress and no plugin assembly: the plugin lookup is reached with the proxy open
    internal sealed class VerifiedProbe : IVpnSelfTestProbe
    {
        public Uri? ProxyUrl { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(Uri? proxyUrl, VpnEgressProbeMode mode, CancellationToken cancellationToken)
        {
            ProxyUrl = proxyUrl ?? ProxyUrl;
            return Task.FromResult(proxyUrl is null
                ? new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "Hostland", null, Asn: "AS64500", CountryIso: "HL", AsnSource: "echo")
                : new VpnSelfTestProbeResult(true, true, "203.0.113.50", null, null, "Exitland", null, Asn: "AS64501", CountryIso: "XL", AsnSource: "echo"));
        }
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test%2Fpage", "GET", "play plugin not registered")]
    [InlineData("/v2", "POST", "v2 plugin not registered")]
    public async Task RealEndpoint_AfterAVerifiedEgress_WhenThePluginLookupFindsNothing_Answers500_AndClosesTheVpnProxy(string path, string method, string expectedError)
    {
        // Arrange
        var connection = "viewer-noplugin-" + Guid.NewGuid().ToString("N");
        var probe = new VerifiedProbe();
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, probe);
        await using var _ = factory;
        using var __ = socket;
        using var content = path == "/v2" ? System.Net.Http.Json.JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var request = RealHostVpnFixture.Request(new HttpMethod(method), path, connection, content);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        using var tcp = new System.Net.Sockets.TcpClient();
        var stillOpen = true;
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, probe.ProxyUrl!.Port).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (System.Net.Sockets.SocketException)
        {
            stillOpen = false;
        }

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(expectedError, body.RootElement.GetProperty("error").GetString());
        Assert.False(stillOpen);
    }

    private sealed class ThrowingPlugins(bool throwInFind, bool throwInBegin) : IPluginHost
    {
        public int BeginCalls { get; private set; }

        public object? Find(IServiceProvider services, string operation) =>
            throwInFind ? throw new InvalidOperationException("plugin contract fault in Find") : new object();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) => throw new InvalidOperationException("not reached");

        public IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            CancellationToken cancellationToken) => throw new InvalidOperationException("not reached");

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath)
        {
            BeginCalls++;
            return throwInBegin ? throw new InvalidOperationException("plugin contract fault in Begin") : new NoScope();
        }

        private sealed class NoScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }

    private static async Task<bool> ProxyStillOpenAsync(Uri proxyUrl)
    {
        using var tcp = new System.Net.Sockets.TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, proxyUrl.Port).WaitAsync(TimeSpan.FromSeconds(5));
            return true;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test%2Fpage", "GET", true, false)]
    [InlineData("/v2", "POST", true, false)]
    [InlineData("/v2", "POST", false, true)]
    public async Task RealEndpoint_WhenFindOrBeginThrowsAfterAVerifiedEgress_Answers500_ClosesTheVpnProxy_AndTheNextRequestIsNotBlocked(string path, string method, bool throwInFind, bool throwInBegin)
    {
        // Arrange
        var connection = "viewer-throwing-" + Guid.NewGuid().ToString("N");
        var probe = new VerifiedProbe();
        var plugins = new ThrowingPlugins(throwInFind, throwInBegin);
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, probe, plugins);
        await using var _ = factory;
        using var __ = socket;
        using var content = path == "/v2" ? System.Net.Http.Json.JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var request = RealHostVpnFixture.Request(new HttpMethod(method), path, connection, content);
        using var content2 = path == "/v2" ? System.Net.Http.Json.JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null;
        using var second = RealHostVpnFixture.Request(new HttpMethod(method), path, connection, content2);

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        var firstProxy = probe.ProxyUrl!;
        var firstStillOpen = await ProxyStillOpenAsync(firstProxy);
        using var response2 = await client.SendAsync(second).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HttpStatusCode.InternalServerError, response2.StatusCode);
        Assert.False(firstStillOpen);
        Assert.Equal(throwInBegin ? 2 : 0, plugins.BeginCalls);
        if (path.StartsWith("/play", StringComparison.Ordinal))
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("play execution failed", body.RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task AV2LookupThatThrowsOrFindsNothing_DoesNotWaitBehindAHeldResolveGate_AndStillClosesTheProxy()
    {
        // Arrange — a gate this test owns, held by someone else's in-flight resolve
        var gate = new SemaphoreSlim(1, 1);
        await gate.WaitAsync();
        var proxy = new FakeProxy();
        var lifetime = new FakeLifetime();

        // Act
        var result = await V2ChromeWaitGate.RunGatedAsync(
            gate, new DefaultHttpContext(), lifetime, CancellationToken.None, new ListLoggerProvider().CreateLogger("t"), "c1", "203.0.113.9",
            _ => throw new InvalidOperationException("plugin contract fault"),
            Failure,
            () => proxy.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, Status(result));
        Assert.Equal(1, proxy.Disposals);
        Assert.Equal(0, gate.CurrentCount); // still held by the other resolve: this request never took or released a permit
    }

    [Fact]
    public async Task AV2ResolveThatThrowsUnderTheGate_ReturnsThePermit_AndClosesTheProxy()
    {
        // Arrange
        var gate = new SemaphoreSlim(1, 1);
        var proxy = new FakeProxy();

        // Act
        var result = await V2ChromeWaitGate.RunGatedAsync(
            gate, new DefaultHttpContext(), new FakeLifetime(), CancellationToken.None, new ListLoggerProvider().CreateLogger("t"), "c1", "203.0.113.9",
            async underGate => await underGate(_ => throw new InvalidOperationException("resolve fault")),
            Failure,
            () => proxy.DisposeAsync());

        // Assert
        Assert.Equal(StatusCodes.Status500InternalServerError, Status(result));
        Assert.Equal(1, proxy.Disposals);
        Assert.Equal(1, gate.CurrentCount);
    }
}
