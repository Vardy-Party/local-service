using System.Collections.Concurrent;

namespace VardyParty.LocalService.Compute;

/// <summary>Outcome of checking where a VPN play session's traffic really leaves the internet.</summary>
public sealed record VpnEgressCheck(
    bool Verified,
    string? Ip,
    string? Country,
    string? Asn,
    string? AsnOrg,
    string? ExitDevice,
    string? ExitHostname,
    string? DirectIp,
    string? DirectCountry,
    string? DirectAsn,
    string? Error,
    DateTimeOffset CheckedAtUtc,
    int? DirectAgeSeconds = null,
    bool DirectStale = false,
    string? AsnSource = null,
    string? Reason = null,
    string? City = null,
    string? Region = null);

/// <summary>
/// Proof that VPN page tests egress through the VPN: before a play session uses the VPN proxy,
/// fetch an IP echo through the very same proxy path the browser is handed (loopback proxy,
/// then the exit device's tunnel) and compare it with this host's own direct egress.
/// <para>
/// Fail-closed policy: a session is verified only when every comparison ran and passed. Three
/// outcomes refuse play (<see cref="VpnEgressCheck.Verified"/> is false, and /play and /v2 return 503):
/// a provider that says the IP is not a VPN exit; <c>egress-unverified</c> when no IP echo came back
/// through the proxy; <c>egress-baseline-unavailable</c> when this host's direct egress is unknown
/// (never read, or the last good value is older than <see cref="DirectMaxAge"/>). A same IP or same
/// country and network as the host also refuses play. <c>egress-network-unknown</c> refuses play when
/// the same-network comparison cannot run: the VPN echo did not report an ASN while the host's is known,
/// or the generic echo failed and only the provider echo came back (provider-only path). <c>egress-provider-unavailable</c>
/// refuses play when the provider exit assertion was required and did not succeed, even if the generic echo passed. Whether IP-only
/// verification is acceptable on the provider-only path is an open policy decision; until decided, it is refused.
/// </para>
/// <para>
/// Only verified results are cached (per connection, for <see cref="VerifiedTtl"/>). A refusal is
/// not cached, so the next play request is the recovery check.
/// </para>
/// </summary>
public sealed class VpnEgressGuard(IVpnSelfTestProbe probe, ILogger<VpnEgressGuard> logger, TimeProvider? time = null)
{
    public const string UnverifiedReason = "egress-unverified";
    public const string BaselineUnavailableReason = "egress-baseline-unavailable";
    public const string NetworkUnknownReason = "egress-network-unknown";

    /// <summary>No source could say which network the VPN exit address belongs to (the echo had no ASN and the second lookup gave none).</summary>
    public const string ExitNetworkUnknownReason = "egress-exit-network-unknown";
    public const string ProviderUnavailableReason = "egress-provider-unavailable";

    public static readonly TimeSpan VerifiedTtl = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan DirectTtl = TimeSpan.FromMinutes(30);

    /// <summary>Hard bound on reusing the last known direct egress after a failed re-read.</summary>
    public static readonly TimeSpan DirectMaxAge = DirectTtl + DirectTtl;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, VpnEgressCheck> _verified = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VpnSelfTestProbeResult? _direct;
    private DateTimeOffset _directAtUtc;

    /// <summary>The latest check (any connection), for status and diagnose views.</summary>
    public VpnEgressCheck? Last { get; private set; }

    public async Task<VpnEgressCheck> VerifyAsync(
        string connectionId,
        string proxyUrl,
        string? exitDevice,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (TryGetFreshProof(connectionId, exitDevice, now, out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            now = _time.GetUtcNow();
            if (TryGetFreshProof(connectionId, exitDevice, now, out cached))
            {
                return cached;
            }

            var direct = await DirectAsync(now, cancellationToken).ConfigureAwait(false);
            var proxy = new Uri(proxyUrl);
            var generic = await probe.ProbeAsync(proxy, VpnEgressProbeMode.Generic, cancellationToken).ConfigureAwait(false);
            VpnSelfTestProbeResult? provider = mode == VpnEgressProbeMode.ProviderExitAssert
                ? await probe.ProbeAsync(proxy, VpnEgressProbeMode.ProviderExitAssert, cancellationToken).ConfigureAwait(false)
                : null;

            var check = Judge(
                generic,
                provider,
                direct.Result,
                exitDevice,
                _time.GetUtcNow(),
                direct.ReadAtUtc,
                direct.Stale,
                providerRequired: mode == VpnEgressProbeMode.ProviderExitAssert);
            Last = check;
            var directAge = check.DirectAgeSeconds is { } age ? age + "s" : "?";
            var directStale = check.DirectStale ? " STALE (reused after a failed re-read)" : string.Empty;
            if (check.Verified)
            {
                _verified[connectionId] = check;
                logger.LogInformation(
                    "VPN egress verified for connection {Connection} via exit device {ExitDevice}: {Ip} country={Country} asn={Asn} ({AsnOrg}) asnSource={AsnSource} exit={ExitHostname}; host direct egress {DirectIp} country={DirectCountry} asn={DirectAsn} read {DirectAge} ago{DirectStale}",
                    connectionId,
                    exitDevice ?? "(unknown)",
                    check.Ip,
                    check.Country ?? "?",
                    check.Asn ?? "?",
                    check.AsnOrg ?? "?",
                    check.AsnSource ?? "?",
                    check.ExitHostname ?? "-",
                    check.DirectIp ?? "?",
                    check.DirectCountry ?? "?",
                    check.DirectAsn ?? "?",
                    directAge,
                    directStale);
            }
            else
            {
                _verified.TryRemove(connectionId, out _);
                logger.LogError(
                    "VPN EGRESS NOT VERIFIED for connection {Connection} via exit device {ExitDevice}: {Error}. Seen {Ip} country={Country} asn={Asn} asnSource={AsnSource} {AsnLookupError}; host direct egress {DirectIp} country={DirectCountry} asn={DirectAsn} read {DirectAge} ago{DirectStale}. Play is refused (fail closed).",
                    connectionId,
                    exitDevice ?? "(unknown)",
                    check.Error,
                    check.Ip ?? "?",
                    check.Country ?? "?",
                    check.Asn ?? "?",
                    check.AsnSource ?? "?",
                    generic.AsnLookupError ?? string.Empty,
                    check.DirectIp ?? "?",
                    check.DirectCountry ?? "?",
                    check.DirectAsn ?? "?",
                    directAge,
                    directStale);
            }

            return check;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forget a connection's proof (its tunnel went away or changed exit).</summary>
    public void Forget(string connectionId) => _verified.TryRemove(connectionId, out _);

    private bool TryGetFreshProof(string connectionId, string? exitDevice, DateTimeOffset now, out VpnEgressCheck proof)
    {
        if (_verified.TryGetValue(connectionId, out proof!)
            && proof.Verified
            && now - proof.CheckedAtUtc < VerifiedTtl
            && string.Equals(proof.ExitDevice, exitDevice, StringComparison.Ordinal))
        {
            return true;
        }

        proof = null!;
        return false;
    }

    internal static VpnEgressCheck Judge(
        VpnSelfTestProbeResult generic,
        VpnSelfTestProbeResult? provider,
        VpnSelfTestProbeResult? direct,
        string? exitDevice,
        DateTimeOffset now,
        DateTimeOffset? directReadAtUtc = null,
        bool directStale = false,
        bool providerRequired = false)
    {
        var ip = generic.Ok ? generic.Ip : provider?.Ok == true ? provider.Ip : null;
        VpnEgressCheck Result(bool ok, string? error, string? reason = null) => new(
            ok,
            ip,
            generic.Ok ? generic.Country : provider?.Country,
            generic.Asn,
            generic.AsnOrg ?? provider?.AsnOrg,
            exitDevice,
            provider?.ExitHostname,
            direct?.Ok == true ? direct.Ip : null,
            direct?.Ok == true ? direct.Country : null,
            direct?.Ok == true ? direct.Asn : null,
            error,
            now,
            direct?.Ok == true && directReadAtUtc is { } readAt ? (int)Math.Max(0, (now - readAt).TotalSeconds) : null,
            direct?.Ok == true && directStale,
            generic.AsnSource,
            ok ? null : reason,
            generic.Ok ? generic.City : provider?.City,
            generic.Ok ? generic.Region : provider?.Region);

        if (provider is { Ok: false, ViaVpn: true, Ip: not null })
        {
            // The provider says this IP is not one of its exits.
            return Result(false, provider.Error ?? "egress IP is not a VPN exit");
        }

        if (string.IsNullOrWhiteSpace(ip))
        {
            // No echo came back, so the exit cannot be proven. The echo host may be down, but the
            // guard cannot tell that apart from a leak, so play is refused until a recheck succeeds.
            return Result(false, UnverifiedReason + ": no IP echo came back through the VPN proxy: " + (generic.Error ?? provider?.Error ?? "unknown"), UnverifiedReason);
        }

        if (direct is not { Ok: true })
        {
            // Without this host's direct egress there is nothing to compare against, so a pass
            // would be a claim without evidence.
            return Result(false, BaselineUnavailableReason + ": this host's direct egress is unknown, so the VPN egress cannot be compared with it", BaselineUnavailableReason);
        }

        if (string.Equals(direct.Ip, ip, StringComparison.OrdinalIgnoreCase)
            || (provider?.Ok == true && string.Equals(direct.Ip, provider.Ip, StringComparison.OrdinalIgnoreCase)))
        {
            return Result(false, "egress IP through the VPN equals this host's direct IP " + direct.Ip);
        }

        if (!generic.Ok)
        {
            // Provider-only path: the generic echo did not run, so the country and network of the
            // VPN side were never compared with this host. Refused until the policy is decided.
            return Result(false, NetworkUnknownReason + ": the generic IP echo through the VPN did not run (provider-only path), so the host network comparison could not run", NetworkUnknownReason);
        }

        if (!string.IsNullOrWhiteSpace(direct.Asn) && string.IsNullOrWhiteSpace(generic.Asn))
        {
            // The VPN echo omitted its ASN (the field is optional), so the same-network check cannot run.
            return Result(false, ExitNetworkUnknownReason + ": no network (ASN) is known for the VPN exit address (the echo reported none"
                + (string.IsNullOrWhiteSpace(generic.AsnLookupError) ? string.Empty : ", and " + generic.AsnLookupError)
                + "), so the host network comparison could not run", ExitNetworkUnknownReason);
        }

        if (!string.IsNullOrWhiteSpace(direct.Asn)
            && string.Equals(direct.Asn, generic.Asn, StringComparison.OrdinalIgnoreCase)
            && SameCountry(direct, generic))
        {
            return Result(false, "egress through the VPN is in this host's own country and network (" + direct.Country + ", " + direct.Asn + ")");
        }

        if (string.IsNullOrWhiteSpace(direct.Asn))
        {
            // The host's own ASN is unknown, so the same-network comparison never ran. A pass here
            // would rest on the IP check alone, which the class doc does not allow.
            return Result(false, NetworkUnknownReason + ": this host's own ASN is unknown, so the host network comparison could not run", NetworkUnknownReason);
        }

        if (providerRequired && provider is not { Ok: true })
        {
            // The provider exit assertion was required for this mode but did not succeed (the request
            // failed, or it reported an error without an IP). The generic echo alone does not prove the
            // exit, so the verdict is refused rather than passed on the IP check.
            return Result(false, ProviderUnavailableReason + ": the provider exit assertion did not succeed (" + (provider?.Error ?? "not run") + "), so the VPN exit is not confirmed", ProviderUnavailableReason);
        }

        return Result(true, null);
    }

    /// <summary>
    /// True unless the two sides are provably in different countries. ISO codes are compared when both sides have
    /// one; otherwise the display names are compared, and only when both are real names (not empty, not a bare code).
    /// What cannot be compared counts as the same country, so a same-network exit is refused rather than passed.
    /// </summary>
    private static bool SameCountry(VpnSelfTestProbeResult a, VpnSelfTestProbeResult b)
    {
        if (!string.IsNullOrWhiteSpace(a.CountryIso) && !string.IsNullOrWhiteSpace(b.CountryIso))
        {
            return string.Equals(a.CountryIso, b.CountryIso, StringComparison.OrdinalIgnoreCase);
        }

        static bool IsName(string? text) => !string.IsNullOrWhiteSpace(text) && text.Trim().Length > 2;
        return !IsName(a.Country) || !IsName(b.Country) || string.Equals(a.Country, b.Country, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The host's direct egress used for a check, with when it was read and whether it is a reused value.</summary>
    private sealed record DirectBaseline(VpnSelfTestProbeResult? Result, DateTimeOffset? ReadAtUtc, bool Stale);

    private async Task<DirectBaseline> DirectAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_direct is { Ok: true } && now - _directAtUtc < DirectTtl)
        {
            return new DirectBaseline(_direct, _directAtUtc, Stale: false);
        }

        var direct = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, cancellationToken).ConfigureAwait(false);
        if (direct.Ok)
        {
            _direct = direct;
            _directAtUtc = now;
            logger.LogInformation(
                "Host direct egress (for VPN leak checks): {Ip} country={Country} asn={Asn} ({AsnOrg})",
                direct.Ip,
                direct.Country ?? "?",
                direct.Asn ?? "?",
                direct.AsnOrg ?? "?");
            return new DirectBaseline(direct, now, Stale: false);
        }

        logger.LogWarning("Host direct egress could not be read ({Error}); VPN leak check reuses the last known value for up to {Minutes} minutes", direct.Error, (int)DirectMaxAge.TotalMinutes);
        return _direct is { Ok: true } && now - _directAtUtc < DirectMaxAge
            ? new DirectBaseline(_direct, _directAtUtc, Stale: true)
            : new DirectBaseline(null, null, Stale: false);
    }
}
