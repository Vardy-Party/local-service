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
/// Issue 33: a /v2 request cancelled while it waits for the one-resolve gate must not release a permit it never took.
/// Program.cs runs the whole gated resolve through <see cref="V2ChromeWaitGate.RunGatedAsync"/> (the lease, the shared
/// <see cref="RequestCancellation"/> decision, the failure branch and the cleanup), and so does the route below, on a gate of its own
/// so tests do not share the process-wide one. The only thing not pinned here is that Program.cs passes <c>OneResolve</c>, its real
/// body, its real failure branch and the proxy disposal.
/// </summary>
public sealed class V2ResolveGateTests
{
    private sealed class RouteState
    {
        public readonly TaskCompletionSource Entering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource BodyStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? EndedStatus;
        public int BodyRuns;
        public int Reports;
        public int Cleanups;
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, RouteState State)> StartAsync(
        SemaphoreSlim gate, Func<CancellationToken, Task<IResult>> body)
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
        app.MapGet("/v2", async (HttpContext http, ILogger<V2ResolveGateTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            try
            {
                state.Entering.TrySetResult();
                var result = await V2ChromeWaitGate.RunGatedAsync(
                    gate, http, lifetime, ct, logger, "c1", "203.0.113.9",
                    async () =>
                    {
                        Interlocked.Increment(ref state.BodyRuns);
                        state.BodyStarted.TrySetResult();
                        return await body(ct);
                    },
                    ex =>
                    {
                        logger.LogError(ex, "/v2 failed");
                        Interlocked.Increment(ref state.Reports);
                        return Task.FromResult(Results.Json(new { error = "execution failed" }, statusCode: StatusCodes.Status500InternalServerError));
                    },
                    () =>
                    {
                        Interlocked.Increment(ref state.Cleanups);
                        return ValueTask.CompletedTask;
                    });
                state.EndedStatus = (result as IStatusCodeHttpResult)?.StatusCode;
                return result;
            }
            finally
            {
                state.Finished.TrySetResult();
            }
        });
        await app.StartAsync();
        return (app, log, state);
    }

    private static async Task<IResult> Waiting(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromSeconds(60), ct);
        return Results.Ok();
    }

    // Unit-level gate rules that the route depends on, with the lease directly
    [Fact]
    public async Task CancelledWhileQueued_LeavesTheGateCountAndTheHoldersPermitUnchanged()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        using var holder = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var queued = V2ChromeWaitGate.EnterResolveAsync(gate, cancel.Token);
        var next = V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var countWhileHolderStillHolds = gate.CurrentCount;
        var nextStartedEarly = next.IsCompleted;
        holder.Dispose();
        using var nextLease = await next.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(0, countWhileHolderStillHolds);
        Assert.False(nextStartedEarly);
        Assert.Equal(0, gate.CurrentCount);
    }

    [Fact]
    public async Task ConcurrentResolves_StillRunOneAtATime()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var running = 0;
        var mostAtOnce = 0;
        var inFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task ResolveAsync(Task? waitBeforeFinishing)
        {
            using var lease = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
            var now = Interlocked.Increment(ref running);
            int seen;
            while ((seen = Volatile.Read(ref mostAtOnce)) < now && Interlocked.CompareExchange(ref mostAtOnce, now, seen) != seen)
            {
            }

            if (waitBeforeFinishing is not null)
            {
                inFirst.TrySetResult();
                await waitBeforeFinishing;
            }

            Interlocked.Decrement(ref running);
        }

        var first = ResolveAsync(finishFirst.Task);
        await inFirst.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = ResolveAsync(null);
        var third = ResolveAsync(null);

        // Act
        var othersWaitingWhileFirstRuns = !second.IsCompleted && !third.IsCompleted;
        finishFirst.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(othersWaitingWhileFirstRuns);
        Assert.Equal(1, mostAtOnce);
        Assert.Equal(1, gate.CurrentCount);
    }

    // The shared helper through the real shutdown middleware, as Program.cs runs it
    [Fact]
    public async Task ClientAbortWhileTheGateIsHeld_EndsQuietlyWith499_BodyNeverRuns_AndTheHoldersPermitIsIntact()
    {
        // Arrange — the gate is held, so the request cannot win it (it may or may not be parked in the wait when the client leaves; both end the same way)
        using var gate = new SemaphoreSlim(1, 1);
        var holder = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var (app, log, state) = await StartAsync(gate, Waiting);
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync("/v2", cancel.Token);
        await state.Entering.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var countWhileHolderHolds = gate.CurrentCount;
        holder.Dispose();

        // Assert
        Assert.Equal(0, countWhileHolderHolds);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(RequestCancellation.ClientClosedStatus, state.EndedStatus);
        Assert.Equal(0, state.BodyRuns);
        Assert.Equal(0, state.Reports);
        Assert.Equal(1, state.Cleanups);
        var lines = log.Snapshot();
        Assert.Contains(lines, l => l.Level == LogLevel.Debug && l.Message.Contains("client went away", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
        Assert.DoesNotContain(lines, l => l.Error is SemaphoreFullException);
    }

    [Fact]
    public async Task ClientAbortAfterTheGateWasWon_EndsQuietlyWith499_AndReturnsThePermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var (app, log, state) = await StartAsync(gate, Waiting);
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync("/v2", cancel.Token);
        await state.BodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var countWhileRunning = gate.CurrentCount;

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(0, countWhileRunning);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(RequestCancellation.ClientClosedStatus, state.EndedStatus);
        Assert.Equal(0, state.Reports);
        Assert.Equal(1, state.Cleanups);
        Assert.DoesNotContain(log.Snapshot(), l => l.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task StopAfterTheGateWasWon_Answers503_AndReturnsThePermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var (app, _, state) = await StartAsync(gate, Waiting);
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync("/v2");
        await state.BodyStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(0, state.Reports);
        Assert.Equal(1, state.Cleanups);
    }

    [Fact]
    public async Task StopWhileTheGateIsHeld_Answers503_BodyNeverRuns_AndTheHoldersPermitIsIntact()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var holder = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var (app, _, state) = await StartAsync(gate, Waiting);
        await using var _ = app;
        using var client = app.GetTestClient();
        var request = client.GetAsync("/v2");
        await state.Entering.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        app.Lifetime.StopApplication();
        using var response = await request.WaitAsync(TimeSpan.FromSeconds(10));
        await state.Finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var countWhileHolderHolds = gate.CurrentCount;
        holder.Dispose();

        // Assert
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("service stopping", body.RootElement.GetProperty("error").GetString());
        Assert.Equal(0, countWhileHolderHolds);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(0, state.BodyRuns);
        Assert.Equal(1, state.Cleanups);
    }

    [Fact]
    public async Task BodyThrowsAfterTheGateWasWon_Answers500_ReportsOnce_AndReturnsThePermit()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var (app, log, state) = await StartAsync(gate, _ => throw new InvalidOperationException("plugin blew up"));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync("/v2");

        // Assert
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(1, state.Reports);
        Assert.Equal(1, state.Cleanups);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Error && l.Message.Contains("/v2 failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASuccessfulResolve_Answers200_ReturnsThePermit_AndCleansUpOnce()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var (app, _, state) = await StartAsync(gate, _ => Task.FromResult(Results.Ok()));
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync("/v2");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(1, state.BodyRuns);
        Assert.Equal(1, state.Cleanups);
        Assert.Equal(0, state.Reports);
    }
}