using Microsoft.AspNetCore.Http;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Turns <see cref="VpnProfileNotPermittedException"/> into a named 403 for every /vpn route
/// that seals or unseals the profile, instead of a bare 500.
/// </summary>
public sealed class VpnProfileRefusalFilter(ILogger<VpnProfileRefusalFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (VpnProfileNotPermittedException)
        {
            logger.LogWarning("VPN profile refused: local-service is not running as its service account");
            return Results.Json(
                new { error = VpnProfileAccess.NotServiceAccountMessage + " Run it as the installed service, or for a source run set Vpn:DevUserProfile=true (Vpn__DevUserProfile) to use a separate developer profile." },
                statusCode: StatusCodes.Status403Forbidden);
        }
    }
}
