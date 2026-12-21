using Microsoft.Extensions.Hosting;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Ends in-flight requests when the service is told to stop. Kestrel only fires <c>RequestAborted</c> when the client
/// goes away, so a <c>/play</c> or <c>/v2</c> that waits on a page (up to 25 s per chip wait) would otherwise hold the
/// graceful shutdown until the host gives up, past the 12 s systemd stop timeout of the snap. The request's
/// <see cref="HttpContext.RequestAborted"/> is replaced by one that also trips on <see cref="IHostApplicationLifetime.ApplicationStopping"/>,
/// so every handler that honours its cancellation token ends at once.
/// </summary>
public sealed class ShutdownAbortMiddleware(RequestDelegate next, IHostApplicationLifetime lifetime, ILogger<ShutdownAbortMiddleware> logger)
{
    /// <summary>How long the host waits for services and requests to stop. Below the 12 s systemd stop timeout, so a stuck stop ends by itself before systemd kills the cgroup.</summary>
    public static readonly TimeSpan HostShutdownTimeout = TimeSpan.FromSeconds(8);

    public async Task InvokeAsync(HttpContext context)
    {
        var clientToken = context.RequestAborted;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(clientToken, lifetime.ApplicationStopping);
        context.RequestAborted = linked.Token;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested && !clientToken.IsCancellationRequested)
        {
            // One line, no stack trace: a stop ending a request is expected, not a failure.
            logger.LogWarning("{Method} {Path} ended because the service is stopping.", context.Request.Method, context.Request.Path);
            if (context.Response.HasStarted)
            {
                // Part of the body is already out: end it as a failure (reset), never as a complete response.
                context.Abort();
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                // Written by hand: no service lookup, because the container may already be going away.
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"error\":\"service stopping\"}", CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}