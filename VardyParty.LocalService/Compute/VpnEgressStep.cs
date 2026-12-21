namespace VardyParty.LocalService.Compute;

/// <summary>
/// The VPN egress check as /play and /v2 run it, in one place for both routes and for the tests: the proxy that was opened for the
/// request is disposed on EVERY way out of the check (verified-but-refused, cancelled by a stop or a client that left, or a failure),
/// and a cancellation is answered by <see cref="RequestCancellation.End"/> (503 on a stop, quiet 499 for a client), exactly as the
/// rest of the route answers it. Before this the check ran outside the route's try, so a cancelled check leaked the proxy and
/// escaped the cancellation decision (local-service #47).
/// </summary>
internal static class VpnEgressStep
{
    /// <summary>
    /// Null when there is no VPN proxy or the egress was verified (the caller carries on and still owns the proxy); otherwise the
    /// response to return, with the proxy already disposed. A failure that is not a stop or a client abort is rethrown after the
    /// proxy is disposed, so the route's host-level handling is unchanged.
    /// </summary>
    internal static async Task<IResult?> VerifyOrEndAsync(
        IAsyncDisposable? proxy,
        Func<Task<VpnEgressCheck>> verify,
        HttpContext http,
        IHostApplicationLifetime lifetime,
        CancellationToken cancellationToken,
        ILogger logger,
        string route,
        string correlationId,
        string remoteIp)
    {
        if (proxy is null)
        {
            return null;
        }

        VpnEgressCheck check;
        try
        {
            check = await verify().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await proxy.DisposeAsync().ConfigureAwait(false);
            if (RequestCancellation.End(ex, http, lifetime, cancellationToken, logger, route, correlationId, remoteIp) is { } ended)
            {
                return ended;
            }

            throw;
        }

        if (check.Verified)
        {
            return null;
        }

        await proxy.DisposeAsync().ConfigureAwait(false);
        return Refusal(check);
    }

    /// <summary>The 503 a refused egress answers, shared so /play and /v2 cannot drift.</summary>
    internal static IResult Refusal(VpnEgressCheck check) =>
        Results.Json(new { error = "vpn egress not verified", reason = check.Reason, detail = check.Error },
            statusCode: StatusCodes.Status503ServiceUnavailable);
}
