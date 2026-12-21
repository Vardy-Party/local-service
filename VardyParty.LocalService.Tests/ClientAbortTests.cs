using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 45: once the V1 plugin lets a cancellation reach the host, a client that leaves during /play or /v2 must end quietly
/// (no error line, no scrape-health report, no 500), a stop must still answer 503, and a real failure must still answer 500.
/// <see cref="RequestCancellation"/> holds that decision for both routes and is what the routes below call, exactly as
/// Program.cs does at the top of its generic catch; the only line not pinned here is each route's call to it.
/// </summary>
public sealed class ClientAbortTests
{
    private sealed class HealthLog
    {
        public int Reports;
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, HealthLog Health)> StartAsync(Func<HttpContext, CancellationToken, Task> work)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new ListLoggerProvider();
        var health = new HealthLog();
        builder.Logging.ClearProviders();
        builder.Configuration["Logging:LogLevel:Default"] = "Debug";
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        var app = builder.Build();
        app.UseMiddleware<ShutdownAbortMiddleware>();
        foreach (var route in new[] { "/play", "/v2" })
        {
            app.MapGet(route, async (HttpContext http, ILogger<ClientAbortTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
            {
                try
                {
                    await work(http, ct);
                    return Results.Ok();
                }
                catch (Exception ex)
                {
                    if (RequestCancellation.End(ex, http, lifetime, ct, logger, route, "c1", "203.0.113.9") is { } ended)
                    {
                        return ended;
                    }

                    logger.LogError(ex, "{Route} failed", route);
                    Interlocked.Increment(ref health.Reports);
                    return Results.Json(new { error = "execution failed" }, statusCode: StatusCodes.Status500InternalServerError);
                }
            });
        }

        await app.StartAsync();
        return (app, log, health);
    }

    private static async Task WaitForLineAsync(ListLoggerProvider log, LogLevel level, string text)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!log.Snapshot().Any(l => l.Level == level && l.Message.Contains(text, StringComparison.Ordinal)))
        {
            Assert.True(DateTime.UtcNow < deadline, $"timed out waiting for the {level} line containing '{text}'");
            await Task.Delay(20);
        }
    }

    // Unit: the classification matrix (the stop wins over the client, neither is a real failure)
    [Theory]
    [InlineData(true, true, false, "Stopping")]
    [InlineData(true, true, true, "Stopping")]
    [InlineData(true, false, true, "ClientAborted")]
    [InlineData(true, false, false, "Failure")]
    [InlineData(false, true, true, "Failure")]
    public void Classify_StopWinsOverClient_AndOnlyACancellationIsEverEitherOfThem(bool isCancellation, bool serviceStopping, bool clientAborted, string expected)
    {
        // Arrange — rows: stop only, stop and client together, client only, neither, and a non-cancellation during a stop
        Exception exception = isCancellation ? new OperationCanceledException() : new InvalidOperationException("plugin blew up");

        // Act
        var kind = RequestCancellation.Classify(exception, serviceStopping, clientAborted);

        // Assert
        Assert.Equal(expected, kind.ToString());
    }

    [Fact]
    public void Classify_ACancellationOfNeitherTheStopNorTheClient_IsARealFailure()
    {
        // Arrange — a plugin-internal timeout
        var exception = new OperationCanceledException("plugin timeout");

        // Act
        var kind = RequestCancellation.Classify(exception, serviceStopping: false, clientAborted: false);

        // Assert
        Assert.Equal(RequestCancellation.Kind.Failure, kind);
    }

    // Business rule + E2E: the outcomes on both routes, through the real shutdown middleware
    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task ClientAbort_IsQuiet_NoErrorLineNoHealthReportAndNo500(string route)
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log, health) = await StartAsync(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        });
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync(route, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await WaitForLineAsync(log, LogLevel.Debug, "client went away");

        // Assert
        var lines = log.Snapshot();
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Warning && l.Message.Contains(route, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
        Assert.Equal(0, health.Reports);
    }

    [Fact]
    public async Task ClientAbort_AfterAStreamedAnswerStarted_EndsQuietlyToo()
    {
        // Arrange — the /v2 shape: the first chunk is out, so there is no status left to write
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log, health) = await StartAsync(async (http, ct) =>
        {
            await http.Response.WriteAsync("first\n", ct);
            await http.Response.Body.FlushAsync(ct);
            firstChunk.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        });
        await using var _ = app;
        using var client = app.GetTestClient();
        var response = await client.GetAsync("/v2", HttpCompletionOption.ResponseHeadersRead);
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[64];
        Assert.True(await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0);

        // Act — the client drops the connection mid-stream
        await stream.DisposeAsync();
        response.Dispose();
        await WaitForLineAsync(log, LogLevel.Debug, "client went away");

        // Assert
        Assert.DoesNotContain(log.Snapshot(), l => l.Level >= LogLevel.Error);
        Assert.Equal(0, health.Reports);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task Stop_StillAnswers503ServiceStopping_WithExactlyOneWarningAndNoHealthReport(string route)
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log, health) = await StartAsync(async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        });
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync(route);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("service stopping", body.RootElement.GetProperty("error").GetString());
        var warning = Assert.Single(log.Snapshot(), l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.Null(warning.Error);
        Assert.DoesNotContain(log.Snapshot(), l => l.Level >= LogLevel.Error);
        Assert.Equal(0, health.Reports);
    }

    [Fact]
    public async Task Stop_AfterAStreamedAnswerStarted_ResetsTheConnectionInsteadOfEndingTheBodyAsComplete()
    {
        // Arrange
        var firstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, _, health) = await StartAsync(async (http, ct) =>
        {
            await http.Response.WriteAsync("first\n", ct);
            await http.Response.Body.FlushAsync(ct);
            firstChunk.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(60), ct);
        });
        await using var _ = app;
        using var client = app.GetTestClient();
        using var response = await client.GetAsync("/v2", HttpCompletionOption.ResponseHeadersRead);
        await firstChunk.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[64];
        Assert.True(await stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) > 0);

        // Act
        app.Lifetime.StopApplication();
        var read = async () =>
        {
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        };

        // Assert
        await Assert.ThrowsAnyAsync<Exception>(() => read().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, health.Reports);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task RealFailure_StillAnswers500_WithTheErrorLineAndOneHealthReport(string route)
    {
        // Arrange
        var (app, log, health) = await StartAsync((_, _) => throw new InvalidOperationException("plugin blew up"));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync(route);

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Error && l.Message.Contains(route, StringComparison.Ordinal));
        Assert.Equal(1, health.Reports);
    }

    [Fact]
    public async Task ACancellationNotCausedByTheClientOrTheStop_IsARealFailure()
    {
        // Arrange — a plugin-internal timeout: the request token is untouched
        var (app, log, health) = await StartAsync((_, _) => throw new OperationCanceledException("plugin timeout"));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync("/play");

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, health.Reports);
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Error);
    }
}
