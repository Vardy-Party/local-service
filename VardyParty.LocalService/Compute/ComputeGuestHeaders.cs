using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Guest header policy for a relayed <c>/v2</c> or <c>/play</c> call.
/// The host tunnel is the only pop-proxy the request may use.
/// <para>
/// A relayed call is not a request that "wants VPN" of this host: the host agent calls its own
/// loopback <c>/v2</c> and <c>/play</c> with the pop-proxy set to the relay tunnel, so page and
/// stream traffic leaves from the paired phone, not from the host PC's network (the one exception
/// is Chrome's own Google infrastructure hosts, see <see cref="PopProxyDirect"/>, which never
/// carried stream traffic). The VPN fail-closed rule (<see cref="VpnPlaybackGate"/>) protects the
/// host PC's network, which these calls do not use, so the host stamps <c>X-Vardy-Vpn: 0</c>
/// over whatever the guest sent. A guest could already send that header itself; stamping it
/// widens nothing and keeps a profile-less host from answering 503 to every relayed call.
/// </para>
/// </summary>
internal static class ComputeGuestHeaders
{
    public static void Copy(HttpRequestMessage request, JsonElement headers)
    {
        if (headers.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var header in headers.EnumerateObject())
        {
            if (header.Name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                || header.Name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || header.Name.Equals(PopProxyHeader.Name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            request.Headers.TryAddWithoutValidation(header.Name, header.Value.GetString());
        }
    }

    /// <summary>
    /// Points the call at the host's relay tunnel (the paired phone's egress) and states that it does
    /// not use this host's own network, replacing any value the guest sent for either header.
    /// </summary>
    public static void AssignHostPopProxy(HttpRequestMessage request, string proxyUrl)
    {
        request.Headers.Remove(PopProxyHeader.Name);
        request.Headers.TryAddWithoutValidation(PopProxyHeader.Name, proxyUrl);
        request.Headers.Remove(VpnPlaybackGate.ClientVpnHeader);
        request.Headers.TryAddWithoutValidation(VpnPlaybackGate.ClientVpnHeader, "0");
    }
}
