namespace VardyParty.LocalService.Compute;

/// <summary>
/// Shared 503-versus-proxy decision for /play and /v2.
/// V2 Chrome still applies ChromeProxyBypass.List from V2.Scrape 0.1.30.
/// That package has no switch for a loopback-only bypass on this path.
/// </summary>
internal static class VpnPlaybackGate
{
    internal readonly record struct Decision(bool Offline, PopConnectProxy? Proxy)
    {
        public static Decision Direct { get; } = new(false, null);

        public static Decision Unavailable { get; } = new(true, null);
    }

    /// <summary>
    /// Header a client sends as "0" while Use VPN is off on that device. Its play calls go
    /// direct; fail-closed stays for clients that want VPN (absent header, old clients).
    /// </summary>
    public const string ClientVpnHeader = "X-Vardy-Vpn";

    public static bool ClientWantsVpn(string? headerValue) => headerValue?.Trim() != "0";

    public static bool BlocksPlayback(VpnSession session, VpnTunnelHub hub, string? connectionId, bool clientWantsVpn = true)
    {
        if (!clientWantsVpn || !session.RequiresExit)
        {
            return false;
        }

        return session.ProfileUnreadable
            || !session.ExitReady
            || string.IsNullOrEmpty(connectionId)
            || !hub.IsConnected(connectionId);
    }

    public static Decision Open(VpnSession session, VpnTunnelHub hub, string? connectionId, bool clientWantsVpn = true)
    {
        if (!clientWantsVpn || !session.RequiresExit)
        {
            return Decision.Direct;
        }

        if (BlocksPlayback(session, hub, connectionId) || string.IsNullOrEmpty(connectionId))
        {
            return Decision.Unavailable;
        }

        return new Decision(false, hub.CreateProxy(connectionId));
    }
}
