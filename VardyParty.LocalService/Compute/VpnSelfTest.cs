using System.Net;
using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// One checked step on the path LocalService uses to fetch through the
/// client's VPN tunnel. Later hops are omitted once an earlier one fails.
/// </summary>
public sealed record VpnSelfTestHop(string Id, bool Ok, string? Detail);

/// <summary>
/// Result of asking the local-service to fetch a public-IP probe through the
/// client's VPN tunnel, with a hop list so a failure names the exact break.
/// </summary>
public sealed record VpnSelfTestReport(
    bool Ok,
    bool ViaVpn,
    string? FailedHop,
    string? Error,
    string? Ip,
    string? City,
    string? Region,
    string? Country,
    IReadOnlyList<VpnSelfTestHop> Hops);

/// <summary>
/// Which public check to run for <c>egress.probe</c>. Provider-specific checks
/// are only used when the stored WireGuard Endpoint looks like that provider.
/// </summary>
public enum VpnEgressProbeMode
{
    /// <summary>Generic JSON IP/geo host — works for any WireGuard exit.</summary>
    Generic,

    /// <summary>
    /// Provider check that also asserts the public IP is that provider's exit
    /// (used when the profile Endpoint is a known Mullvad relay host).
    /// </summary>
    ProviderExitAssert
}

/// <summary>
/// Fetches a small JSON probe either direct or through a
/// <see cref="PopConnectProxy"/> so a Client can prove the local-service is
/// pulling through its WireGuard exit.
/// </summary>
public interface IVpnSelfTestProbe
{
    Task<VpnSelfTestProbeResult> ProbeAsync(
        Uri? proxyUrl,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken);
}

/// <summary>Outcome of the final egress hop only (HTTP through the proxy).</summary>
public sealed record VpnSelfTestProbeResult(
    bool Ok,
    bool ViaVpn,
    string? Ip,
    string? City,
    string? Region,
    string? Country,
    string? Error,
    /// <summary>Provider exit hostname when the provider check confirmed the exit.</summary>
    string? ExitHostname = null,
    /// <summary>HTTP status from the probe host when a response was received.</summary>
    int? StatusCode = null,
    /// <summary>Autonomous system of the egress IP (e.g. "AS2856"), when the probe host reports it.</summary>
    string? Asn = null,
    /// <summary>Network operator of the egress IP, when the probe host reports it.</summary>
    string? AsnOrg = null,
    /// <summary>ISO 3166 country code of the egress IP, when known (compared in preference to the display name).</summary>
    string? CountryIso = null,
    /// <summary>Where the ASN came from: <c>echo</c>, <c>lookup</c> (second lookup by IP), or <c>none</c>.</summary>
    string? AsnSource = null,
    /// <summary>Why the second ASN lookup gave nothing, when it ran and failed.</summary>
    string? AsnLookupError = null);

/// <summary>
/// Walks each hop LocalService needs before /play and /v2 can leave through
/// this connection's tunnel, then runs the egress probe. Stops at the first
/// failure so <see cref="VpnSelfTestReport.FailedHop"/> is precise.
/// </summary>
public static class VpnSelfTest
{
    public const string HopVpnEnabled = "vpn.enabled";
    public const string HopProfileReadable = "profile.readable";
    /// <summary>
    /// Stored conf unseals, parses as a single WireGuard peer, and
    /// matches the session's device/endpoint labels. Never puts PrivateKey in detail.
    /// </summary>
    public const string HopConfValid = "conf.valid";
    public const string HopConnectionId = "connection.id";
    public const string HopTunnelConnected = "tunnel.connected";
    public const string HopExitReady = "exit.ready";
    public const string HopProxyOpen = "proxy.open";
    public const string HopEgressProbe = "egress.probe";

    public static async Task<VpnSelfTestReport> RunAsync(
        VpnSession session,
        VpnTunnelHub hub,
        string? connectionId,
        VpnEgressGuard guard,
        CancellationToken cancellationToken)
    {
        var hops = new List<VpnSelfTestHop>(8);

        if (!session.RequiresExit)
        {
            hops.Add(Fail(HopVpnEnabled, "vpn is off"));
            return Report(hops);
        }

        hops.Add(Pass(HopVpnEnabled));

        if (session.ProfileUnreadable)
        {
            hops.Add(Fail(HopProfileReadable, "WireGuard profile could not be read"));
            return Report(hops);
        }

        hops.Add(Pass(HopProfileReadable));

        if (!TryValidateStoredConf(session, out var confDetail, out var confError, out var probeMode))
        {
            hops.Add(Fail(HopConfValid, confError ?? "WireGuard conf is invalid"));
            return Report(hops);
        }

        hops.Add(Pass(HopConfValid, confDetail));

        if (string.IsNullOrWhiteSpace(connectionId))
        {
            hops.Add(Fail(HopConnectionId, "X-Vardy-Connection header is missing"));
            return Report(hops);
        }

        hops.Add(Pass(HopConnectionId));

        if (!hub.IsConnected(connectionId))
        {
            hops.Add(Fail(HopTunnelConnected, "this client's VPN tunnel websocket is not connected"));
            return Report(hops);
        }

        hops.Add(Pass(HopTunnelConnected));

        if (!session.ExitReady)
        {
            hops.Add(Fail(HopExitReady, "exit owner has not marked the tunnel ready (or the owner tunnel dropped)"));
            return Report(hops);
        }

        hops.Add(Pass(HopExitReady));

        PopConnectProxy? proxy = null;
        try
        {
            try
            {
                proxy = hub.CreateProxy(connectionId);
            }
            catch (InvalidOperationException ex)
            {
                hops.Add(Fail(HopProxyOpen, ex.Message));
                return Report(hops);
            }

            hops.Add(Pass(HopProxyOpen, proxy.ProxyUrl));

            // The very same verdict /play, /v2 and /mp use: one code path, so diagnostics cannot say OK while the guard refuses.
            var exitDevice = session.Status(includeToken: false).ExitDevice;
            var check = await guard.VerifyAsync(connectionId, proxy.ProxyUrl, exitDevice, probeMode, cancellationToken)
                .ConfigureAwait(false);
            if (!check.Verified)
            {
                hops.Add(Fail(HopEgressProbe, check.Error ?? "egress not verified"));
                return Report(hops, viaVpn: true);
            }

            hops.Add(Pass(HopEgressProbe, FormatLocation(check)));
            return new VpnSelfTestReport(
                true,
                true,
                null,
                null,
                check.Ip,
                check.City,
                check.Region,
                check.Country,
                hops);
        }
        finally
        {
            if (proxy is not null)
            {
                await proxy.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>HTTP status for a finished report (200 / 4xx / 5xx).</summary>
    public static int StatusCodeFor(VpnSelfTestReport report) =>
        report.Ok
            ? 200
            : report.FailedHop switch
            {
                HopVpnEnabled => 409,
                HopConnectionId => 400,
                HopEgressProbe => 502,
                _ => 503
            };

    /// <summary>
    /// Unseal the stored WireGuard conf, parse it as a single peer, and
    /// confirm the session's public labels still match that file. Detail never
    /// includes PrivateKey — only device name and Endpoint.
    /// </summary>
    internal static bool TryValidateStoredConf(
        VpnSession session,
        out string? detail,
        out string? error,
        out VpnEgressProbeMode probeMode)
    {
        detail = null;
        probeMode = VpnEgressProbeMode.Generic;
        if (!session.TryReadConf(out var conf, out error))
        {
            return false;
        }

        if (!WireGuardProfileParser.TryParse(conf, out var profile, out error) || profile is null)
        {
            return false;
        }

        probeMode = profile.UsesProviderExitAssert
            ? VpnEgressProbeMode.ProviderExitAssert
            : VpnEgressProbeMode.Generic;

        var status = session.Status(includeToken: false);
        if (!string.IsNullOrWhiteSpace(status.ServerLabel)
            && !string.Equals(status.ServerLabel, profile.ServerLabel, StringComparison.Ordinal))
        {
            error = "stored ServerLabel '" + status.ServerLabel + "' does not match conf Endpoint '" + profile.ServerLabel + "'";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(status.ExitDevice)
            && !string.Equals(status.ExitDevice, profile.DeviceName, StringComparison.Ordinal))
        {
            error = "stored exit device '" + status.ExitDevice + "' does not match conf device '" + profile.DeviceName + "'";
            return false;
        }

        detail = profile.Describe() + "; DNS " + profile.Dns;
        error = null;
        return true;
    }

    private static VpnSelfTestReport Report(List<VpnSelfTestHop> hops, bool viaVpn = false)
    {
        var failed = hops.LastOrDefault(static h => !h.Ok);
        return new VpnSelfTestReport(
            false,
            viaVpn,
            failed?.Id,
            failed?.Detail,
            null,
            null,
            null,
            null,
            hops);
    }

    private static VpnSelfTestHop Pass(string id, string? detail = null) => new(id, true, detail);

    private static VpnSelfTestHop Fail(string id, string detail) => new(id, false, detail);

    private static string? FormatLocation(VpnEgressCheck check)
    {
        if (string.IsNullOrWhiteSpace(check.Ip))
        {
            return null;
        }

        var place = string.Join(", ", new[] { check.City, check.Region, check.Country }.Where(static p => !string.IsNullOrWhiteSpace(p)));
        var text = string.IsNullOrEmpty(place) ? check.Ip : check.Ip + " (" + place + ")";
        return string.IsNullOrWhiteSpace(check.ExitHostname) ? text : text + "; exit " + check.ExitHostname;
    }
}
public sealed class HttpVpnSelfTestProbe(IConfiguration configuration) : IVpnSelfTestProbe
{
    /// <summary>Generic IP/geo JSON — any WireGuard exit.</summary>
    public static readonly Uri GenericProbeUri = new("https://ifconfig.co/json");

    /// <summary>
    /// Provider exit assert (only when the profile Endpoint is a Mullvad relay).
    /// Not mentioned in user-facing status text.
    /// </summary>
    public static readonly Uri ProviderExitAssertUri = new("https://am.i.mullvad.net/json");

    public async Task<VpnSelfTestProbeResult> ProbeAsync(
        Uri? proxyUrl,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken)
    {
        var probeUri = ResolveProbeUri(mode);
        using var handler = new HttpClientHandler
        {
            UseProxy = proxyUrl is not null,
            Proxy = proxyUrl is null ? null : new WebProxy(proxyUrl)
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        string body;
        try
        {
            using var response = await client.GetAsync(probeUri, cancellationToken).ConfigureAwait(false);
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var statusCode = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                // PopConnectProxy answers 502 when the tunnel CONNECT open fails.
                var detail = statusCode == 502 && proxyUrl is not null
                    ? "tunnel CONNECT to " + probeUri.Host + " failed (proxy 502)"
                    : "probe returned " + statusCode + " from " + probeUri.Host;
                return new VpnSelfTestProbeResult(
                    false,
                    proxyUrl is not null,
                    null,
                    null,
                    null,
                    null,
                    detail,
                    StatusCode: statusCode);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var detail = ex is TaskCanceledException && !cancellationToken.IsCancellationRequested
                ? "probe timed out reaching " + probeUri.Host + " through the VPN proxy"
                : "probe request to " + probeUri.Host + " failed through the VPN proxy";
            return new VpnSelfTestProbeResult(
                false,
                proxyUrl is not null,
                null,
                null,
                null,
                null,
                detail);
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var ip = root.TryGetProperty("ip", out var ipEl) ? ipEl.GetString() : null;
            var city = root.TryGetProperty("city", out var cityEl) ? cityEl.GetString() : null;
            var country = root.TryGetProperty("country", out var countryEl)
                ? countryEl.GetString()
                : root.TryGetProperty("country_name", out var countryName)
                    ? countryName.GetString()
                    : root.TryGetProperty("country_iso", out var countryIso)
                        ? countryIso.GetString()
                        : null;
            var region = root.TryGetProperty("region", out var regionEl)
                ? regionEl.GetString()
                : root.TryGetProperty("region_code", out var regionCode)
                    ? regionCode.GetString()
                    : null;

            if (string.IsNullOrWhiteSpace(ip))
            {
                return new VpnSelfTestProbeResult(
                    false,
                    proxyUrl is not null,
                    null,
                    null,
                    null,
                    null,
                    "probe JSON from " + probeUri.Host + " had no ip");
            }

            string? exitHostname = null;
            if (mode == VpnEgressProbeMode.ProviderExitAssert)
            {
                var providerExit = root.TryGetProperty("mullvad_exit_ip", out var exitEl)
                    && exitEl.ValueKind == JsonValueKind.True;
                exitHostname = root.TryGetProperty("mullvad_exit_ip_hostname", out var hostEl)
                    ? hostEl.GetString()
                    : null;

                // Through the VPN proxy the public IP must match the provider
                // exit assert — otherwise traffic is not leaving via the tunnel.
                if (proxyUrl is not null && !providerExit)
                {
                    return new VpnSelfTestProbeResult(
                        false,
                        true,
                        ip,
                        city,
                        region,
                        country,
                        "egress IP " + ip + " is not leaving through the VPN exit");
                }
            }

            var asn = root.TryGetProperty("asn", out var asnEl) && asnEl.ValueKind == JsonValueKind.String
                ? asnEl.GetString()
                : null;
            var asnOrg = root.TryGetProperty("asn_org", out var asnOrgEl) && asnOrgEl.ValueKind == JsonValueKind.String
                ? asnOrgEl.GetString()
                : root.TryGetProperty("organization", out var orgEl) && orgEl.ValueKind == JsonValueKind.String
                    ? orgEl.GetString()
                    : null;

            var isoCode = root.TryGetProperty("country_iso", out var isoEl) && isoEl.ValueKind == JsonValueKind.String
                ? isoEl.GetString()
                : null;
            string? asnSource = string.IsNullOrWhiteSpace(asn) ? "none" : "echo";
            string? lookupError = null;
            if (string.IsNullOrWhiteSpace(asn) && AsnLookupUriFor(ip!) is { } lookupUri)
            {
                // The echo host's database has no network for this address (seen for Mullvad's IPv6 exits, where it
                // also names the wrong country). Ask a second source about the same IP; the lookup goes direct, as it
                // carries only the public exit address and no profile data.
                var lookup = await LookupAsync(lookupUri, LookupTimeout(), cancellationToken).ConfigureAwait(false);
                lookupError = lookup.Error;
                if (lookup.Asn is not null)
                {
                    asn = lookup.Asn;
                    asnOrg = lookup.AsnOrg ?? asnOrg;
                    asnSource = "lookup";
                    if (!string.IsNullOrWhiteSpace(lookup.CountryIso))
                    {
                        // The ISO code is what the same-country check compares; the echo's display name stays as it is
                        // (only filled when the echo had none), so the two sides never differ just by spelling.
                        isoCode = lookup.CountryIso;
                        country = string.IsNullOrWhiteSpace(country) ? lookup.CountryIso : country;
                    }
                }
            }

            return new VpnSelfTestProbeResult(
                true,
                proxyUrl is not null,
                ip,
                city,
                region,
                country,
                null,
                exitHostname,
                Asn: asn,
                AsnOrg: asnOrg,
                CountryIso: isoCode,
                AsnSource: asnSource,
                AsnLookupError: lookupError);
        }
        catch (JsonException)
        {
            return new VpnSelfTestProbeResult(
                false,
                proxyUrl is not null,
                null,
                null,
                null,
                null,
                "probe from " + probeUri.Host + " returned invalid json");
        }
    }

    /// <summary>Second lookup of an IP's network: ipinfo's JSON by default, or <c>Vpn:AsnLookupUrl</c> ({ip} is replaced). Off when only a probe URL override is configured.</summary>
    public const string DefaultAsnLookupTemplate = "https://ipinfo.io/{ip}/json";

    private Uri? AsnLookupUriFor(string ip)
    {
        var template = configuration["Vpn:AsnLookupUrl"];
        if (string.IsNullOrWhiteSpace(template))
        {
            // A configured probe URL (tests, private echo hosts) means no third-party call unless asked for.
            if (!string.IsNullOrWhiteSpace(configuration["Vpn:SelfTestProbeUrl"]))
            {
                return null;
            }

            template = DefaultAsnLookupTemplate;
        }

        return BuildLookupUri(template, ip);
    }

    /// <summary>
    /// The lookup URL for <paramref name="ip"/>, or null. Only a global unicast address is ever sent (the echo host
    /// is not trusted to steer the URL), <c>{ip}</c> must sit in the path or query (never the host part), and the
    /// scheme must be https unless the host is loopback.
    /// </summary>
    internal static Uri? BuildLookupUri(string template, string ip)
    {
        if (!TryGlobalAddress(ip, out var address))
        {
            return null;
        }

        var schemeEnd = template.IndexOf("://", StringComparison.Ordinal);
        var firstPathSlash = schemeEnd < 0 ? -1 : template.IndexOf('/', schemeEnd + 3);
        var placeholder = template.IndexOf("{ip}", StringComparison.Ordinal);
        if (schemeEnd < 0 || firstPathSlash < 0 || placeholder < firstPathSlash)
        {
            return null;
        }

        if (!Uri.TryCreate(template.Replace("{ip}", address.ToString(), StringComparison.Ordinal), UriKind.Absolute, out var uri))
        {
            return null;
        }

        var loopback = uri.IsLoopback;
        return (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && loopback)) ? uri : null;
    }

    /// <summary>A routable unicast address: not loopback, private, link-local, unique-local, multicast, unspecified, mapped or scoped.</summary>
    internal static bool TryGlobalAddress(string text, out IPAddress address)
    {
        address = IPAddress.None;
        if (!IPAddress.TryParse(text, out var parsed) || parsed.IsIPv4MappedToIPv6 || (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && parsed.ScopeId != 0))
        {
            return false;
        }

        if (IPAddress.IsLoopback(parsed) || parsed.Equals(IPAddress.Any) || parsed.Equals(IPAddress.IPv6Any) || parsed.IsIPv6Multicast
            || parsed.IsIPv6LinkLocal || parsed.IsIPv6SiteLocal || parsed.IsIPv6UniqueLocal)
        {
            return false;
        }

        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = parsed.GetAddressBytes();
            var unusable = b[0] == 0 || b[0] == 10 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168);
            if (unusable)
            {
                return false;
            }
        }

        address = parsed;
        return true;
    }

    /// <summary>One shared client: no system proxy (the lookup is deliberately direct), no redirects, a bounded body, and a fixed user agent with no version or host data.</summary>
    private static readonly HttpClient LookupClient = CreateLookupClient();

    private static HttpClient CreateLookupClient()
    {
        var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan, // each call carries its own limit
            MaxResponseContentBufferSize = 16 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VardyPartyLocalService");
        return client;
    }
    private sealed record AsnLookup(string? Asn, string? AsnOrg, string? CountryIso, string? Error);

    /// <summary>Per-lookup time limit: <c>Vpn:AsnLookupTimeoutMs</c>, default 10 s.</summary>
    private TimeSpan LookupTimeout() =>
        int.TryParse(configuration["Vpn:AsnLookupTimeoutMs"], out var ms) && ms is > 0 and <= 60_000
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.FromSeconds(10);

    private static async Task<AsnLookup> LookupAsync(Uri uri, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            using var response = await LookupClient.GetAsync(uri, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new AsnLookup(null, null, null, "lookup returned " + (int)response.StatusCode + " from " + uri.Host);
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
            var root = doc.RootElement;
            string? asn = null;
            string? org = null;
            if (root.TryGetProperty("asn", out var asnEl) && asnEl.ValueKind == JsonValueKind.String)
            {
                asn = asnEl.GetString();
                org = root.TryGetProperty("asn_org", out var orgEl) && orgEl.ValueKind == JsonValueKind.String ? orgEl.GetString() : null;
            }
            else if (root.TryGetProperty("org", out var orgText) && orgText.ValueKind == JsonValueKind.String
                && orgText.GetString() is { Length: > 2 } text
                && text.StartsWith("AS", StringComparison.OrdinalIgnoreCase) && char.IsDigit(text[2]))
            {
                // "AS197854 Eisenia AB"
                var space = text.IndexOf(' ');
                asn = space < 0 ? text : text[..space];
                org = space < 0 ? null : text[(space + 1)..].Trim();
            }

            var iso = root.TryGetProperty("country", out var cEl) && cEl.ValueKind == JsonValueKind.String ? cEl.GetString() : null;
            return string.IsNullOrWhiteSpace(asn)
                ? new AsnLookup(null, null, null, "lookup from " + uri.Host + " had no ASN")
                : new AsnLookup(asn, org, iso is { Length: 2 } ? iso.ToUpperInvariant() : null, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
            || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // A cancel by the caller (a stop, a client that left) is not a lookup failure and is not caught here.
            return new AsnLookup(null, null, null, "lookup request to " + uri.Host + " failed");
        }
    }

    private Uri ResolveProbeUri(VpnEgressProbeMode mode)
    {
        var configured = configuration["Vpn:SelfTestProbeUrl"];
        if (!string.IsNullOrWhiteSpace(configured)
            && Uri.TryCreate(configured, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            return uri;
        }

        return mode == VpnEgressProbeMode.ProviderExitAssert
            ? ProviderExitAssertUri
            : GenericProbeUri;
    }
}
