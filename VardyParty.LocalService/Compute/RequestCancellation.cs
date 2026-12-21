namespace VardyParty.LocalService.Compute;

/// <summary>
/// How a /play or /v2 request that ended in a cancellation is answered, in one place for both routes:
/// a stop wins (503 <c>service stopping</c>, one warning), a client that left is not a failure (one Debug line, no scrape-health
/// report, status 499), and anything else is a real failure that the route reports as before.
/// </summary>
internal static class RequestCancellation
{
    /// <summary>The status nginx and others use for "client closed request"; nobody reads it, the client is gone.</summary>
    public const int ClientClosedStatus = 499;

    internal enum Kind
    {
        /// <summary>Not a cancellation, or one that neither the stop nor the client caused (a plugin-internal timeout): a real failure.</summary>
        Failure,
        Stopping,
        ClientAborted,
    }

    /// <summary>The stop is checked first: on a stop the request token trips too, and the stop is the answer.</summary>
    internal static Kind Classify(Exception exception, bool serviceStopping, bool clientAborted) =>
        exception is not OperationCanceledException ? Kind.Failure
        : serviceStopping ? Kind.Stopping
        : clientAborted ? Kind.ClientAborted
        : Kind.Failure;

    /// <summary>
    /// The response for a stop or a vanished client, or null when <paramref name="exception"/> is a real failure that the caller reports.
    /// When a streamed answer had already started, a stop resets the connection (the Client must see a failure, not a finished body)
    /// and a vanished client gets nothing more.
    /// </summary>
    public static IResult? End(
        Exception exception,
        HttpContext httpContext,
        IHostApplicationLifetime lifetime,
        CancellationToken requestAborted,
        ILogger logger,
        string route,
        string correlationId,
        string remoteIp)
    {
        switch (Classify(exception, lifetime.ApplicationStopping.IsCancellationRequested, requestAborted.IsCancellationRequested))
        {
            case Kind.Stopping:
                logger.LogWarning("[{CorrelationId}] {Route} for {RemoteIp} ended because the service is stopping", correlationId, route, remoteIp);
                if (httpContext.Response.HasStarted)
                {
                    httpContext.Abort();
                    return Results.Empty;
                }

                return Results.Json(new { error = "service stopping" }, statusCode: StatusCodes.Status503ServiceUnavailable);
            case Kind.ClientAborted:
                logger.LogDebug("[{CorrelationId}] {Route} for {RemoteIp} ended because the client went away", correlationId, route, remoteIp);
                return httpContext.Response.HasStarted ? Results.Empty : Results.StatusCode(ClientClosedStatus);
            default:
                return null;
        }
    }
}
