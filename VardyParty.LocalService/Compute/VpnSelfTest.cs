using System.Net;
using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// One checked step on the path LocalService uses to fetch through the
/// client's VPN tunnel. Later hops are omitted once an earlier one fails.
/// </summary>
/// <param name="Reason">The guard's stable refusal code when the hop failed with one (the egress probe), otherwise null.</param>
public sealed record VpnSelfTestHop(string Id, bool Ok, string? Detail, string? Reason = null);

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
    IReadOnlyList<VpnSelfTestHop> Hops,
    /// <summary>Age of the earlier pass this answer rests on, when the check just run got no usable answer; otherwise null.</summary>
    int? HeldAgeSeconds = null);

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

    /// <summary>
    /// This host's own public address as seen on ONE IP family (no proxy), so the guard can compare a VPN exit with the host on both
    /// families of a dual-stack host (local-service #43). A host with no route in that family answers a not-Ok result. The default
    /// answers not-Ok, so a probe that cannot force a family adds nothing to the comparison.
    /// </summary>
    Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken) =>
        Task.FromResult(new VpnSelfTestProbeResult(false, false, null, null, null, null, "a family-specific direct probe is not supported by this probe"));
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
    /// <summary>Where the ASN came from: <c>echo</c>, or <c>none</c> when the echo host reported none.</summary>
    string? AsnSource = null,
    /// <summary>
    /// A forced-family direct probe only: the host definitively has no usable address in that family (no DNS answer for it, no route,
    /// or the connection was refused). A timeout or a 5xx is NOT definitive and leaves this false (local-service #56).
    /// </summary>
    bool NoAddressInFamily = false,
    /// <summary>The answer came from a check site further down the list, because the sites before it gave none.</summary>
    bool FromFallbackSite = false);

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

            // One answer with /play and /v2: this check is recorded as theirs is, and answers as they would.
            var exitDevice = session.Status(includeToken: false).ExitDevice;
            var check = await guard.SelfTestAsync(
                    connectionId, proxy.ProxyUrl, exitDevice, probeMode, cancellationToken, () => session.ExitIdentity(connectionId))
                .ConfigureAwait(false);
            if (!check.Verified)
            {
                hops.Add(new VpnSelfTestHop(HopEgressProbe, false, EgressHopDetail(check), check.Reason));
                return Report(hops, viaVpn: true);
            }

            var detail = FormatLocation(check);
            var heldAge = check.HeldAge is { } age ? (int?)age.TotalSeconds : null;
            if (heldAge is not null)
            {
                detail += "; held: verified " + heldAge + " s ago, the check just now got no usable answer";
            }

            hops.Add(Pass(HopEgressProbe, detail));
            return new VpnSelfTestReport(
                true,
                true,
                null,
                null,
                check.Ip,
                check.City,
                check.Region,
                check.Country,
                hops,
                heldAge);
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

    /// <summary>
    /// The egress hop's detail as <c>reason: text</c>. The guard's older coded refusals already start with their code, so their text
    /// is unchanged; the refusals that had no code get it as a prefix, which keeps the old text as a substring.
    /// </summary>
    internal static string EgressHopDetail(VpnEgressCheck check)
    {
        var text = check.Error ?? "egress not verified";
        return string.IsNullOrEmpty(check.Reason) || text.StartsWith(check.Reason + ":", StringComparison.Ordinal)
            ? text
            : check.Reason + ": " + text;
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
public sealed class HttpVpnSelfTestProbe(IConfiguration configuration, TimeProvider? time = null) : IVpnSelfTestProbe
{
    /// <summary>The pause before the check sites are asked again.</summary>
    internal static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(500);

    /// <summary>How often the generic sites are each asked, and the provider check (which has no substitute) is tried.</summary>
    internal const int GenericRounds = 2;
    internal const int ProviderTries = 3;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Generic IP/geo JSON — any WireGuard exit.</summary>
    public static readonly Uri GenericProbeUri = new("https://ifconfig.co/json");

    /// <summary>
    /// Asked when <see cref="GenericProbeUri"/> gives no usable answer, so that one check site which is down does not refuse play
    /// (Vardy-Party/Client#589). Every verdict is the same whichever of the two answered.
    /// </summary>
    public static readonly Uri FallbackProbeUri = new("https://ipinfo.io/json");

    /// <summary>
    /// Provider exit assert (only when the profile Endpoint is a Mullvad relay).
    /// Not mentioned in user-facing status text.
    /// </summary>
    public static readonly Uri ProviderExitAssertUri = new("https://am.i.mullvad.net/json");

    public Task<VpnSelfTestProbeResult> ProbeAsync(
        Uri? proxyUrl,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken) =>
        ProbeCoreAsync(proxyUrl, mode, family: null, cancellationToken);

    public Task<VpnSelfTestProbeResult> ProbeDirectAsync(System.Net.Sockets.AddressFamily family, CancellationToken cancellationToken) =>
        ProbeCoreAsync(null, VpnEgressProbeMode.Generic, family, cancellationToken);

    internal static readonly TimeSpan FamilyProbeConnectTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan FamilyProbeTimeout = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan ProxiedProbeTimeout = TimeSpan.FromSeconds(20);
    /// <summary>
    /// The host's own read through the generic sites: what leaves room, inside one check's 20 s, for the read of the other IP family
    /// that follows it (<see cref="FamilyProbeTimeout"/>).
    /// </summary>
    internal static readonly TimeSpan HostProbeTimeout = TimeSpan.FromSeconds(11);
    /// <summary>The part of the time the first round of tries shares, so that a slow answer still gets a long try.</summary>
    internal const double FirstRoundShare = 0.8;

    /// <summary>One direct connection that dials only addresses of <paramref name="family"/> (TLS and the Host header stay those of the echo host).</summary>
    private static SocketsHttpHandler FamilyHandler(System.Net.Sockets.AddressFamily family) => new()
    {
        UseProxy = false,
        // A black-holed route in one family must not hold the guard's gate for the 20 s a proxied probe may take.
        ConnectTimeout = FamilyProbeConnectTimeout,
        ConnectCallback = async (context, token) =>
        {
            var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, family, token).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
            }

            var socket = new System.Net.Sockets.Socket(family, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token).ConfigureAwait(false);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    /// <summary>
    /// Asks the check sites until one answers. Each is asked in turn, then, after a short pause, all of them again; the provider check
    /// is tried <see cref="ProviderTries"/> times. A forced-family read asks each once. Every site is reached the same way (the proxy
    /// through the tunnel, or direct for the host's own address), so a tunnel that drops between tries fails the next one and never
    /// sends it direct. All the tries share the time one check has.
    /// </summary>
    private Task<VpnSelfTestProbeResult> ProbeCoreAsync(
        Uri? proxyUrl,
        VpnEgressProbeMode mode,
        System.Net.Sockets.AddressFamily? family,
        CancellationToken cancellationToken) =>
        AskSitesAsync(
            ResolveProbeUris(mode, family),
            family is not null ? 1 : mode == VpnEgressProbeMode.ProviderExitAssert ? ProviderTries : GenericRounds,
            family is not null ? FamilyProbeTimeout : proxyUrl is null ? HostProbeTimeout : ProxiedProbeTimeout,
            _time,
            (site, timeout, token) => ProbeSiteAsync(site, proxyUrl, mode, family, timeout, token),
            cancellationToken);

    /// <summary>
    /// The order and the time limit of the tries, apart from the HTTP. A site that showed an address has answered: nothing more is
    /// asked, so a refusal is never replaced. The first round's tries share <see cref="FirstRoundShare"/>
    /// of the time and the retries what is left, so a quick failure leaves its time to the later ones. When none answers, the first site's failure is returned; it says the host has no address in a family
    /// only when every try said so, so that a site which is merely down, or has no address in that family, proves nothing.
    /// </summary>
    internal static async Task<VpnSelfTestProbeResult> AskSitesAsync(
        IReadOnlyList<Uri> sites,
        int rounds,
        TimeSpan budget,
        TimeProvider time,
        Func<Uri, TimeSpan, CancellationToken, Task<VpnSelfTestProbeResult>> ask,
        CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var triesLeft = sites.Count * rounds;
        VpnSelfTestProbeResult? first = null;
        var noAddress = true;
        for (var round = 0; round < rounds; round++)
        {
            if (round > 0)
            {
                await Task.Delay(RetryPause, time, cancellationToken).ConfigureAwait(false);
            }

            for (var index = 0; index < sites.Count; index++, triesLeft--)
            {
                var left = budget - time.GetElapsedTime(started) - RetryPause * (rounds - 1 - round);
                if (first is not null && left <= TimeSpan.Zero)
                {
                    return first with { NoAddressInFamily = noAddress };
                }

                var firstRound = budget * FirstRoundShare - time.GetElapsedTime(started);
                var timeout = round == 0 && rounds > 1 && firstRound > TimeSpan.Zero ? firstRound / (sites.Count - index) : left / triesLeft;
                var result = await ask(sites[index], timeout, cancellationToken).ConfigureAwait(false);
                if (Answered(result))
                {
                    return index == 0 ? result : result with { FromFallbackSite = true };
                }

                first ??= result;
                noAddress &= result.NoAddressInFamily;
            }
        }

        return first! with { NoAddressInFamily = noAddress };
    }
    /// <summary>The site said which address it saw, whether or not that address is accepted.</summary>
    private static bool Answered(VpnSelfTestProbeResult result) => result.Ok || result.Ip is not null;

    private static async Task<VpnSelfTestProbeResult> ProbeSiteAsync(
        Uri probeUri,
        Uri? proxyUrl,
        VpnEgressProbeMode mode,
        System.Net.Sockets.AddressFamily? family,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        using HttpMessageHandler handler = family is { } forced
            ? FamilyHandler(forced)
            : new HttpClientHandler
            {
                UseProxy = proxyUrl is not null,
                Proxy = proxyUrl is null ? null : new WebProxy(proxyUrl)
            };
        using var client = new HttpClient(handler) { Timeout = timeout };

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
                ? "probe timed out reaching " + probeUri.Host + Via(family)
                : "probe request to " + probeUri.Host + " failed" + Via(family);
            return new VpnSelfTestProbeResult(
                false,
                proxyUrl is not null,
                null,
                null,
                null,
                null,
                detail,
                NoAddressInFamily: family is not null && IsNoAddressInFamily(ex));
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

            if (!System.Net.IPAddress.TryParse(ip, out _))
            {
                return new VpnSelfTestProbeResult(
                    false,
                    proxyUrl is not null,
                    null,
                    null,
                    null,
                    null,
                    "probe from " + probeUri.Host + " did not answer an IP address");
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

            var org = root.TryGetProperty("org", out var orgText) && orgText.ValueKind == JsonValueKind.String
                ? orgText.GetString()
                : null;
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
            // The fallback site writes the network as one "AS64500 Name" field and the country as its two-letter code.
            if (string.IsNullOrWhiteSpace(asn) && AsnAndName.Match(org ?? string.Empty) is { Success: true } network)
            {
                asn = network.Groups["asn"].Value;
                asnOrg ??= network.Groups["name"].Value;
            }

            if (isoCode is null && country is { Length: 2 })
            {
                isoCode = country;
            }

            string asnSource = string.IsNullOrWhiteSpace(asn) ? "none" : "echo";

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
                AsnSource: asnSource);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: JSON of another shape (not an object, or a field that is not text).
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

    /// <summary>
    /// True when a forced-family probe failed because the host has no usable address in that family: no DNS answer for it, no route, or
    /// the connection was refused. A timeout (the route may be slow or briefly down) and anything above the transport are not.
    /// </summary>
    internal static bool IsNoAddressInFamily(Exception exception)
    {
        for (var inner = exception; inner is not null; inner = inner.InnerException)
        {
            if (inner is System.Net.Sockets.SocketException socket)
            {
                return socket.SocketErrorCode is
                    System.Net.Sockets.SocketError.HostNotFound or
                    System.Net.Sockets.SocketError.NoData or
                    System.Net.Sockets.SocketError.NetworkUnreachable or
                    System.Net.Sockets.SocketError.HostUnreachable or
                    System.Net.Sockets.SocketError.ConnectionRefused or
                    System.Net.Sockets.SocketError.AddressFamilyNotSupported or
                    System.Net.Sockets.SocketError.AddressNotAvailable;
            }
        }

        return false;
    }

    /// <summary>Where the probe went: through the VPN proxy, or (a forced-family probe) direct on that family.</summary>
    private static string Via(System.Net.Sockets.AddressFamily? family) => family switch
    {
        null => " through the VPN proxy",
        System.Net.Sockets.AddressFamily.InterNetworkV6 => " directly over IPv6",
        _ => " directly over IPv4",
    };

    private static readonly System.Text.RegularExpressions.Regex AsnAndName = new(
        @"^(?<asn>AS\d+)\s+(?<name>.+)$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The sites to ask, in order. A configured <c>Vpn:SelfTestProbeUrl</c> replaces the built-in ones, with
    /// <c>Vpn:SelfTestFallbackProbeUrl</c> as its fallback if that is configured too. The provider exit assert has only the
    /// provider to ask. The built-in fallback has no IPv6 address, so a forced-IPv6 read does not ask it: it could only fail, and
    /// would take half of the time the first site has.
    /// </summary>
    internal IReadOnlyList<Uri> ResolveProbeUris(VpnEgressProbeMode mode, System.Net.Sockets.AddressFamily? family)
    {
        if (Configured("Vpn:SelfTestProbeUrl") is { } configured)
        {
            return Configured("Vpn:SelfTestFallbackProbeUrl") is { } fallback ? [configured, fallback] : [configured];
        }

        if (mode == VpnEgressProbeMode.ProviderExitAssert)
        {
            return [ProviderExitAssertUri];
        }

        return family == System.Net.Sockets.AddressFamily.InterNetworkV6 ? [GenericProbeUri] : [GenericProbeUri, FallbackProbeUri];
    }

    private Uri? Configured(string key) =>
        Uri.TryCreate(configuration[key], UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
}
