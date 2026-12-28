namespace VardyParty.LocalService.Compute;

/// <summary>
/// Shared 503-versus-proxy decision for /play and /v2.
/// V2 Chrome still applies ChromeProxyBypass.List from V2.Scrape 0.1.30.
/// That package has no switch for a loopback-only bypass on this path.
/// </summary>
internal static class VpnPlaybackGate
{
    /// <summary>503 body text: the exit is not usable (unreadable or disabled profile, no live tunnel).</summary>
    public const string ExitOfflineError = "vpn exit is offline";

    /// <summary>503 body text: the Client wants VPN but this local-service has never stored a VPN profile.</summary>
    public const string NoProfileError = "no vpn profile on this local-service";

    internal readonly record struct Decision(bool Offline, PopConnectProxy? Proxy, string? Error = null, string? Server = null)
    {
        public static Decision Direct { get; } = new(false, null);

        public static Decision Unavailable(string error) => new(true, null, error);
    }

    /// <summary>
    /// Header a client sends as "0" while Use VPN is off on that device. Its play calls go
    /// direct; everything else (absent header, old clients, any other value) wants VPN.
    /// </summary>
    public const string ClientVpnHeader = "X-Vardy-Vpn";

    public static bool ClientWantsVpn(string? headerValue) => headerValue?.Trim() != "0";

    /// <summary>
    /// The reason a request must be refused with a 503, or null when it may continue. A client
    /// that wants VPN is refused unless a live exit is ready for its connection: the stored state
    /// of this local-service never turns that into a direct route.
    /// </summary>
    public static string? Refusal(VpnSession session, VpnTunnelHub hub, string? connectionId, bool clientWantsVpn = true) =>
        clientWantsVpn ? RefusalFor(session.ExitState(), hub, connectionId) : null;

    private static string? RefusalFor(VpnExitState state, VpnTunnelHub hub, string? connectionId)
    {
        return state switch
        {
            VpnExitState.Missing => NoProfileError,
            VpnExitState.Ready when !string.IsNullOrEmpty(connectionId) && hub.IsConnected(connectionId) => null,
            _ => ExitOfflineError
        };
    }

    public static bool BlocksPlayback(VpnSession session, VpnTunnelHub hub, string? connectionId, bool clientWantsVpn = true) =>
        Refusal(session, hub, connectionId, clientWantsVpn) is not null;

    public static Decision Open(VpnSession session, VpnTunnelHub hub, string? connectionId, bool clientWantsVpn = true)
    {
        if (!clientWantsVpn)
        {
            return Decision.Direct;
        }

        var state = session.ExitState(out var server);
        if (RefusalFor(state, hub, connectionId) is { } error)
        {
            return Decision.Unavailable(error);
        }

        return new Decision(false, hub.CreateProxy(connectionId!, server), Server: server);
    }
}
