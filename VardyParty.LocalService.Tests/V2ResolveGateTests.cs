using System.Net;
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
/// Before the lease, the route's finally released unconditionally: a free gate plus a cancelled token threw an unhandled
/// SemaphoreFullException, and a queued cancel handed the holder's permit to a second request, so two resolves ran at once.
/// The route below has the same shape as Program.cs (lease taken inside the try, disposed in the finally, the shared
/// <see cref="RequestCancellation"/> decision in the catch) on a gate of its own, so tests do not share the process-wide one.
/// </summary>
public sealed class V2ResolveGateTests
{
    private sealed class RouteState
    {
        public readonly TaskCompletionSource Entering = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int? EndedStatus;
        public int Reports;
        public int Unhandled;
    }

    private static async Task<(WebApplication App, ListLoggerProvider Log, RouteState State)> StartAsync(SemaphoreSlim gate)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        var log = new ListLoggerProvider();
        var state = new RouteState();
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Debug);
        builder.Logging.AddProvider(log);
        builder.Configuration["Logging:LogLevel:Default"] = "Debug";
        var app = builder.Build();
        app.UseMiddleware<ShutdownAbortMiddleware>();
        app.MapGet("/v2", async (HttpContext http, ILogger<V2ResolveGateTests> logger, IHostApplicationLifetime lifetime, CancellationToken ct) =>
        {
            IDisposable? lease = null;
            try
            {
                state.Entering.TrySetResult();
                lease = await V2ChromeWaitGate.EnterResolveAsync(gate, ct);
                return Results.Ok();
            }
            catch (Exception ex)
            {
                if (RequestCancellation.End(ex, http, lifetime, ct, logger, "/v2", "c1", "203.0.113.9") is { } ended)
                {
                    state.EndedStatus = (ended as IStatusCodeHttpResult)?.StatusCode;
                    return ended;
                }

                if (ex is SemaphoreFullException)
                {
                    Interlocked.Increment(ref state.Unhandled);
                }

                logger.LogError(ex, "/v2 failed");
                Interlocked.Increment(ref state.Reports);
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }
            finally
            {
                lease?.Dispose();
            }
        });
        await app.StartAsync();
        return (app, log, state);
    }

    private static async Task WaitForLineAsync(ListLoggerProvider log, string text)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!log.Snapshot().Any(l => l.Message.Contains(text, StringComparison.Ordinal)))
        {
            await Task.Yield();
            Assert.False(timeout.IsCancellationRequested, $"timed out waiting for the log line containing '{text}'");
        }
    }

    // Business rule: a queued cancel changes nothing for the holder, and resolves still run one at a time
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
        var secondWaitingWhileFirstRuns = !second.IsCompleted && !third.IsCompleted;
        finishFirst.SetResult();
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(secondWaitingWhileFirstRuns);
        Assert.Equal(1, mostAtOnce);
        Assert.Equal(1, gate.CurrentCount);
    }

    // E2E through the real middleware pipeline: a client that leaves while queued ends quietly (issue 46's catch), not 500
    [Fact]
    public async Task ClientAbortWhileQueued_EndsQuietlyWith499_NoUnhandledException_AndTheHoldersPermitIntact()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var holder = await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var (app, log, state) = await StartAsync(gate);
        await using var _ = app;
        using var client = app.GetTestClient();
        using var cancel = new CancellationTokenSource();
        var request = client.GetAsync("/v2", cancel.Token);
        await state.Entering.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Act
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await WaitForLineAsync(log, "client went away");
        var countWhileHolderHolds = gate.CurrentCount;
        holder.Dispose();

        // Assert
        Assert.Equal(0, countWhileHolderHolds);
        Assert.Equal(1, gate.CurrentCount);
        Assert.Equal(RequestCancellation.ClientClosedStatus, state.EndedStatus);
        Assert.Equal(0, state.Reports);
        Assert.Equal(0, state.Unhandled);
        var lines = log.Snapshot();
        Assert.DoesNotContain(lines, l => l.Level >= LogLevel.Error);
        Assert.DoesNotContain(lines, l => l.Error is SemaphoreFullException);
    }

    [Fact]
    public async Task AFreeGate_AnswersOkAndGivesThePermitBack()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var (app, _, _) = await StartAsync(gate);
        await using var _ = app;
        using var client = app.GetTestClient();

        // Act
        using var response = await client.GetAsync("/v2");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, gate.CurrentCount);
    }
}