using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Issue 38: a stop must end in-flight /play and /v2 requests at once, inside the 12 s systemd stop timeout.</summary>
public sealed class ShutdownAbortTests
{
    private sealed record LogLine(LogLevel Level, string Message, Exception? Error);

    private sealed class ListLoggerProvider : ILoggerProvider
    {
        public List<LogLine> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(ListLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Lines)
                {
                    owner.Lines.Add(new LogLine(logLevel, formatter(state, exception), exception));
                }
            }
        }
    }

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

        // Assert
        Assert.False(before);
        Assert.True(token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)));
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Business rule
    [Fact]
    public async Task InFlightRequest_WhenTheServiceStops_EndsAtOnceWith503AndOneWarningWithoutAStackTrace()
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
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        lock (log.Lines)
        {
            var stopLines = log.Lines.Where(l => l.Message.Contains("stopping", StringComparison.Ordinal)).ToList();
            var warning = Assert.Single(stopLines);
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Null(warning.Error);
            Assert.DoesNotContain(log.Lines, l => l.Level >= LogLevel.Error);
        }
    }

    [Fact]
    public async Task InFlightRequest_WhenTheClientGoesAwayAndTheServiceIsNotStopping_IsNotReportedAsAStop()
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
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync("/hang", cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await Task.Delay(200);

        // Assert
        lock (log.Lines)
        {
            Assert.DoesNotContain(log.Lines, l => l.Message.Contains("service is stopping", StringComparison.Ordinal));
        }
    }

    // E2E: the real host
    [Fact]
    public async Task RealHost_UsesTheShortShutdownTimeoutAndStillServesRequests()
    {
        // Arrange
        await using var factory = new LocalServiceWebApplicationFactory();
        using var client = factory.CreateClient();

        // Act
        using var health = await client.GetAsync("/health");
        var options = factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;

        // Assert
        Assert.Equal(System.Net.HttpStatusCode.OK, health.StatusCode);
        Assert.Equal(ShutdownAbortMiddleware.HostShutdownTimeout, options.ShutdownTimeout);
        Assert.True(options.ShutdownTimeout < TimeSpan.FromSeconds(12));
    }
}