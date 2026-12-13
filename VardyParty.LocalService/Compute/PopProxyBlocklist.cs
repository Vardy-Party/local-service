namespace VardyParty.LocalService.Compute;

/// <summary>
/// Analytics, ad and tracker hosts the scrape browser never needs. The loopback proxy answers
/// 403 for them before any dial, so they never cross the VPN exit (or the paired phone): each
/// one is a relay the exit device has to carry, and the VPN's own DNS often blocks them, so
/// they only hang and fail (seen 6 Dec 2026: google-analytics opened 0 failed 12 on the TV).
/// Players, CDNs, fonts and script CDNs are not listed: a stream page must still load.
/// </summary>
public static class PopProxyBlocklist
{
    /// <summary>Host suffixes (a host matches the apex or any subdomain).</summary>
    public static readonly string[] HostSuffixes =
    [
        // Google analytics and ads (not google.com, gstatic.com or googleapis.com).
        ".google-analytics.com",
        ".analytics.google.com",
        ".googletagmanager.com",
        ".googletagservices.com",
        ".googleadservices.com",
        ".googlesyndication.com",
        ".doubleclick.net",
        ".adservice.google.com",
        // Other analytics and trackers.
        ".histats.com",
        ".statcounter.com",
        ".scorecardresearch.com",
        ".hotjar.com",
        ".clarity.ms",
        ".mc.yandex.ru",
        ".static.cloudflareinsights.com",
        ".connect.facebook.net",
        ".usrpubtrck.com",
        // Ad exchanges and pop-under networks common on stream pages.
        ".rapidadexchange.com",
        ".acscdn.com",
        ".adcash.com",
        ".popads.net",
        ".popcash.net",
        ".propellerads.com",
        ".onclickads.net",
        ".exoclick.com",
        ".juicyads.com",
        ".adsterra.com",
        ".highperformanceformat.com",
        ".mgid.com",
        ".taboola.com",
        ".outbrain.com",
        ".amazon-adsystem.com",
        ".adnxs.com",
        ".criteo.com",
        ".pubmatic.com",
        ".rubiconproject.com",
        ".openx.net",
        ".clickadu.com",
        ".hilltopads.com",
        ".profitableratecpmnetwork.com",
        ".xadsmart.com",
        ".whos.amung.us",
        ".waust.at",
        ".czernik.org",
        ".aqml.org",
        ".onepyrincehyarey.org",
        ".bicea.org",
        ".afders.org",
        ".capitalhospitals.org",
        ".fibulaeanicut.com",
        ".unwedunnigh.com",
        ".lauansaltire.com",
        ".overturncogentconcealment.com",
        ".breachbillboardpredestination.com",
        ".totalav.com",
        ".llvpn.com",
        ".ntwkbc21.com",
        ".ntwkbc42.com",
    ];

    public static bool IsBlocked(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        var name = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length == 0 || System.Net.IPAddress.TryParse(name.Trim('[', ']'), out _))
        {
            return false;
        }

        foreach (var suffix in HostSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.Ordinal) || name.Equals(suffix[1..], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
