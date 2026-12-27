using System.Net;
using Microsoft.AspNetCore.Http;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Protocol rule SRV-SEC-02: VPN secrets (the WireGuard conf, the exit tunnel token, and the
/// requests that present it) never cross the LAN in plain text. Routes that carry one are
/// served only over HTTPS, or over loopback (this machine). The deprecated plain-HTTP
/// listener answers 426 for them; it keeps serving everything else to old clients.
/// </summary>
public static class VpnSecretTransport
{
    public const string Error = "https is required for this VPN route";

    private static readonly string[] SecretPaths =
    [
        "/vpn/profile", "/vpn/enable", "/vpn/ready", "/vpn/stage", "/vpn/disable", "/vpn/tunnel", "/vpn/measure"
    ];

    /// <summary>True when the request reads or presents a VPN secret.</summary>
    public static bool CarriesSecrets(PathString path)
    {
        var value = path.Value?.TrimEnd('/') ?? "";
        foreach (var secret in SecretPaths)
        {
            if (string.Equals(value, secret, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// HTTPS, or a loopback peer. A null peer address is an in-process host (TestServer),
    /// which never touches a network.
    /// </summary>
    public static bool IsPrivateChannel(bool isHttps, IPAddress? remote)
    {
        if (isHttps || remote is null)
        {
            return true;
        }

        if (remote.IsIPv4MappedToIPv6)
        {
            remote = remote.MapToIPv4();
        }

        return IPAddress.IsLoopback(remote);
    }

    public static bool Refuses(HttpContext context) =>
        CarriesSecrets(context.Request.Path)
        && !IsPrivateChannel(context.Request.IsHttps, context.Connection.RemoteIpAddress);
}
