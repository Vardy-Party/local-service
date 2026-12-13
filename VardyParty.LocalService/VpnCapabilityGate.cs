using VardyParty.LocalService.Client.Discovery;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService;

/// <summary>
/// Advertises the <c>vpn</c> capability only when this host can seal a WireGuard
/// profile. Test hosts use an ephemeral seal; production requires the
/// local-service account (mirror <see cref="V2ScrapeGate"/> for <c>mp.chrome</c>).
/// </summary>
public sealed record VpnCapabilityGate(bool Enabled)
{
    public static VpnCapabilityGate ForHost(bool testingHost, bool devUserProfile = false) =>
        ForHost(testingHost, devUserProfile, VpnProfileAccess.IsServiceProcess);

    /// <param name="devUserProfile">The resolved developer profile mode (<see cref="VpnDevProfile"/>), not the raw key.</param>
    /// <param name="isServiceProcess">Seam over <see cref="VpnProfileAccess.IsServiceProcess"/>.</param>
    public static VpnCapabilityGate ForHost(bool testingHost, bool devUserProfile, Func<bool> isServiceProcess) =>
        testingHost || devUserProfile
            ? new VpnCapabilityGate(true)
            : new VpnCapabilityGate(isServiceProcess());

    public static VpnCapabilityGate FromValue(bool enabled) => new(enabled);

    public string[] FilterCapabilities(IEnumerable<string> capabilities) =>
        Enabled
            ? capabilities.ToArray()
            : capabilities
                .Where(c => !string.Equals(c, DiscoveryCapabilities.Vpn, StringComparison.OrdinalIgnoreCase))
                .ToArray();
}
