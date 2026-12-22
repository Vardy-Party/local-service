namespace VardyParty.LocalService.Compute;

/// <summary>
/// What /play and /v2 run once the VPN proxy is open and the egress is verified, in one place for both routes and the tests: the
/// whole rest of the request (plugin lookup, request scope, the resolve itself) runs inside one try, so a throw anywhere in it
/// (a plugin contract fault in <c>StrategyPlugins.Find</c> or <c>Begin</c> included, local-service #55) is answered the same way
/// and <paramref name="cleanup"/> (the proxy disposal) runs on every path. A stop answers 503 and a client that left ends quietly
/// (<see cref="RequestCancellation.End"/>); anything else goes to <paramref name="onFailure"/>.
/// </summary>
internal static class RouteGuard
{
    internal static async Task<IResult> RunAsync(
        string route,
        HttpContext http,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken,
        ILogger logger,
        string correlationId,
        string remoteIp,
        Func<Task<IResult>> body,
        Func<Exception, Task<IResult>> onFailure,
        Func<ValueTask> cleanup)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (RequestCancellation.End(ex, http, lifetime, cancellationToken, logger, route, correlationId, remoteIp) is { } ended)
            {
                return ended;
            }

            return await onFailure(ex).ConfigureAwait(false);
        }
        finally
        {
            await cleanup().ConfigureAwait(false);
        }
    }
}
