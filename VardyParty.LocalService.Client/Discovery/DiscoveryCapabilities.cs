namespace VardyParty.LocalService.Client.Discovery;

public static class DiscoveryCapabilities
{
    /// <summary>
    /// Local service accepts <c>/play/{url}?stream={name}</c> for multi-stream player pages.
    /// </summary>
    public const string PlayStreamQuery = "play.stream";

    /// <summary>
    /// Local service accepts <c>POST /v2</c> for a page labelled with the v2 strategy.
    /// </summary>
    public const string Mp = "v2";

    /// <summary>
    /// Local service resolves v2 pages (<c>POST /v2</c>) with a browser it starts
    /// itself (the Playwright-installed chromium, or an explicit / installed Chrome),
    /// not a Playwright-launched Chromium.
    /// </summary>
    public const string V2Chrome = "v2.chrome";

    /// <summary>
    /// Local service can share this machine as a compute host
    /// (<c>/compute/host/*</c>) so another device can use it via an invite.
    /// </summary>
    public const string ComputeHost = "compute.host";

    /// <summary>
    /// Local service can POST scrape outcomes to the Worker stream-health DO
    /// when the client opts in and supplies match/API context on <c>/play</c>/<c>/v2</c>.
    /// </summary>
    public const string ScrapeHealth = "scrape.health";

    /// <summary>
    /// Local service can store a sealed WireGuard profile and proxy
    /// <c>/play</c>/<c>/v2</c> through a Client VPN tunnel (<c>/vpn/*</c>).
    /// </summary>
    public const string Vpn = "vpn";

    public static readonly string[] All = [PlayStreamQuery, Mp, V2Chrome, ComputeHost, ScrapeHealth, Vpn];

    public static bool SupportsPlayStreamQuery(IEnumerable<string>? capabilities) =>
        Has(capabilities, PlayStreamQuery);

    public static bool SupportsV2Chrome(IEnumerable<string>? capabilities) =>
        Has(capabilities, V2Chrome) || Has(capabilities, "mp.chrome");

    public static bool SupportsComputeHost(IEnumerable<string>? capabilities) =>
        Has(capabilities, ComputeHost);

    public static bool SupportsScrapeHealth(IEnumerable<string>? capabilities) =>
        Has(capabilities, ScrapeHealth);

    public static bool SupportsVpn(IEnumerable<string>? capabilities) =>
        Has(capabilities, Vpn);

    /// <summary>
    /// True when the service advertises <c>v2</c> (or legacy <c>mp</c> / <c>madplay</c>).
    /// </summary>
    public static bool SupportsMp(IEnumerable<string>? capabilities) =>
        Has(capabilities, Mp) || Has(capabilities, "mp") || Has(capabilities, "madplay");

    private static bool Has(IEnumerable<string>? capabilities, string name) =>
        capabilities?.Any(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase)) == true;
}
