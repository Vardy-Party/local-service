namespace VardyParty.LocalService.Compute;

/// <summary>
/// A client that left (Next/Previous, a chip pick, a closed tab) while a /play or /v2 was running is not a failure of the service:
/// no error line, no scrape-health report, no 500. Used after the service-stopping catch, so a stop still answers 503.
/// </summary>
internal static class ClientAbort
{
    /// <summary>The status nginx and others use for "client closed request"; nobody reads it, the client is gone.</summary>
    public const int StatusCode = 499;

    /// <summary>Logs one Debug line and returns the status result for the vanished client.</summary>
    public static IResult End(ILogger logger, string route, string correlationId, string remoteIp)
    {
        logger.LogDebug("[{CorrelationId}] {Route} for {RemoteIp} ended because the client went away", correlationId, route, remoteIp);
        return Results.StatusCode(StatusCode);
    }
}
