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

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 45: once the V1 plugin lets a cancellation reach the host, a client that leaves during /play or /v2 must end quietly
/// (no error line, no scrape-health report, no 500), a stop must still answer 503, and a real failure must still answer 500.
/// The routes below use the host's catch order and its <see cref="ClientAbort"/> helper; the plugin loading of the real
/// routes is reflection over DLLs, which a test cannot stand in for.
/// </summary>
public sealed class ClientAbortTests
{
    private sealed class HealthLog
    {
        public int Reports;
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, HealthLog Health)> StartAsync(Func<CancellationToken, Task> work)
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
                    await work(ct);
                    return Results.Ok();
                }
                catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
                {
                    logger.LogWarning("{Route} ended because the service is stopping", route);
                    return Results.Json(new { error = "service stopping" }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return ClientAbort.End(logger, route, "c1", "203.0.113.9");
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "{Route} failed", route);
                    Interlocked.Increment(ref health.Reports);
                    return Results.Json(new { error = "execution failed" }, statusCode: StatusCodes.Status500InternalServerError);
                }
            });
        }

        await app.StartAsync();
        return (app, log, health);
    }

    // Unit
    [Fact]
    public async Task End_LogsOneDebugLineAndAnswers499()
    {
        // Arrange
        var log = new ListLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Debug).AddProvider(log));
        var logger = factory.CreateLogger("test");

        // Act
        var result = ClientAbort.End(logger, "/play", "c1", "203.0.113.9");

        // Assert
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(499, status.StatusCode);
        var line = Assert.Single(log.Snapshot());
        Assert.Equal(LogLevel.Debug, line.Level);
        Assert.Contains("client went away", line.Message, StringComparison.Ordinal);
        await Task.CompletedTask;
    }

    // Business rule + E2E: the three outcomes on both routes, through the real shutdown middleware
    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task ClientAbort_IsQuiet_NoErrorLineNoHealthReportAndNo500(string route)
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log, health) = await StartAsync(async ct =>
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
        });
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync(route, cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await handlerDone.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await app.StopAsync();

        // Assert
        var lines = log.Snapshot();
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Warning && l.Message.Contains(route, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
        Assert.Contains(lines, l => l.Level == LogLevel.Debug && l.Message.Contains("client went away", StringComparison.Ordinal));
        Assert.Equal(0, health.Reports);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task Stop_StillAnswers503ServiceStopping_WithOneWarningAndNoHealthReport(string route)
    {
        // Arrange
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (app, log, health) = await StartAsync(async ct =>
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
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Warning && l.Message.Contains("service is stopping", StringComparison.Ordinal));
        Assert.DoesNotContain(log.Snapshot(), l => l.Level >= LogLevel.Error);
        Assert.Equal(0, health.Reports);
    }

    [Theory]
    [InlineData("/play")]
    [InlineData("/v2")]
    public async Task RealFailure_StillAnswers500_WithTheErrorLineAndOneHealthReport(string route)
    {
        // Arrange
        var (app, log, health) = await StartAsync(_ => throw new InvalidOperationException("plugin blew up"));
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
        var (app, log, health) = await StartAsync(_ => throw new OperationCanceledException("plugin timeout"));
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
