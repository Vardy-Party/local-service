namespace VardyParty.LocalService.Discovery;

public sealed class DiscoveryRuntimeState
{
    public required int HttpPort { get; init; }

    /// <summary>HTTPS port, or 0 when this host serves plain HTTP only (tests, loopback probe).</summary>
    public int HttpsPort { get; init; }

    /// <summary>
    /// SHA-256 (lowercase hex) of the TLS certificate, null without HTTPS. This is a hint
    /// on an unauthenticated broadcast: clients must not trust it on its own.
    /// </summary>
    public Func<string?>? CertSha256 { get; init; }

    /// <summary>True while plain HTTP is served only for clients that predate HTTPS.</summary>
    public bool HttpDeprecated { get; init; }

    /// <summary>
    /// Capabilities advertised on <c>/health</c>, mDNS, and UDP after
    /// V2ScrapeGate / VpnCapabilityGate filters.
    /// </summary>
    public required string[] Capabilities { get; init; }
}
