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
    string? Region = null,
    TimeSpan? HeldAge = null,
    string? HeldFor = null);

/// <summary>
/// What a check says about the exit. <see cref="Refused"/> takes an answer that shows the exit is wrong; everything else that did
/// not pass is <see cref="NotChecked"/>. <see cref="Held"/> is a check that got no answer while an earlier pass for the same exit
/// stands. Play is allowed on <see cref="Verified"/> and <see cref="Held"/> only.
/// </summary>
public enum VpnEgressVerdict
{
    Verified,
    Held,
    NotChecked,
    Refused
}

/// <summary>The latest check as GET /vpn reports it, with when the current exit last passed.</summary>
public sealed record VpnEgressState(VpnEgressCheck Check, VpnEgressVerdict Verdict, DateTimeOffset? ProvenAtUtc);

/// <summary>
/// Proof that VPN page tests egress through the VPN: before a play session uses the VPN proxy,
/// fetch an IP echo through the very same proxy path the browser is handed (loopback proxy,
/// then the exit device's tunnel) and compare it with this host's own direct egress.
/// <para>
/// Fail-closed policy: a session is verified only when every comparison ran and passed. Three
/// outcomes refuse play (<see cref="VpnEgressCheck.Verified"/> is false, and /play and /v2 return 503):
/// a provider that says the IP is not a VPN exit (<c>egress-not-a-provider-exit</c>); <c>egress-unverified</c> when no IP echo came back
/// through the proxy; <c>egress-baseline-unavailable</c> when this host's direct egress is unknown
/// (never read, or the last good value is older than <see cref="DirectMaxAge"/>). A same IP (<c>egress-same-address</c>) or same
/// country and network (<c>egress-same-network</c>) as the host also refuses play. <c>egress-network-unknown</c> refuses play when
/// the host's own ASN is unknown, or the generic echo failed and only the provider echo came back (provider-only path).
/// <c>egress-provider-unavailable</c> refuses play when the provider exit assertion was required and did not succeed,
/// even if the generic echo passed.
/// </para>
/// <para>
/// Hybrid rule (local-service #41): when both networks are known the exit must not be on the host's own network and country.
/// When the exit's ASN is unknown (the echo omitted it) but the host's is known, the exit is accepted because its public
/// IP differs from the host's real IP, which is required before anything else; this is looser than comparing networks and is a
/// deliberate decision. The host's real IP is read on both IP families (the family the first echo answered in, then the other one,
/// local-service #43), so an exit on the host's real address in either family is refused; a host with no address in the other family
/// (or an unreadable one) adds nothing to compare, so an exit in that family is still accepted (the First Possum case). If the host's real IP cannot be determined, play is refused. When no ASN is known on either side the
/// verdict is <c>egress-exit-network-unknown</c>.
/// </para>
/// <para>
/// Only verified results are cached (per connection, for <see cref="VerifiedTtl"/>), and only for the exit they were read through
/// (<see cref="VpnExitIdentity"/>). A refusal is not cached and drops every proof, so the next play request is the recovery check.
/// /play and the self-test record and read the same proofs (local-service #116).
/// </para>
/// <para>
/// A proof's age is read from the wall clock and from the monotonic one: it is used only while both are inside the limit, so that
/// setting the clock back does not lengthen it. A different address seen through the exit drops every proof of the old one.
/// </para>
/// <para>
/// The one loosening (local-service #118): when a check ends <c>egress-unverified</c> or <c>egress-provider-unavailable</c>, a pass
/// for this same exit that is no older than <see cref="HoldLimit"/> is held and play is allowed on it. An address that was seen
/// must be the proven one. A refusal drops every proof, so nothing is held after one. A held pass does not renew its own age.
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

    /// <summary>The exit's public address is this host's own real address.</summary>
    public const string SameAddressReason = "egress-same-address";

    /// <summary>The exit is in this host's own country and network.</summary>
    public const string SameNetworkReason = "egress-same-network";

    /// <summary>The provider says the address is not one of its VPN exits.</summary>
    public const string NotProviderExitReason = "egress-not-a-provider-exit";

    public static readonly TimeSpan VerifiedTtl = TimeSpan.FromMinutes(5);

    /// <summary>How old a pass may be and still allow play while the check sites do not answer.</summary>
    public static readonly TimeSpan HoldLimit = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The longest the host's own address may be read for while an earlier value can be reused, and while none can. The rest of
    /// <see cref="CheckBudget"/> is the exit's: a slow host-side read never stops the exit being asked.
    /// </summary>
    internal static readonly TimeSpan DirectRefreshBudget = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DirectFirstBudget = TimeSpan.FromSeconds(10);

    /// <summary>The longest one check may take, all its lookups and their retries included. The Client waits 25 s for a self-test.</summary>
    public static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan DirectTtl = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How long a TRANSIENT "no address found in the other family" (a timeout or 5xx) is trusted before it is read again. Short on purpose:
    /// a one-off failure must not switch the other-family comparison off for the whole <see cref="DirectTtl"/>. A definitive no-address
    /// answer (no DNS answer, no route, refused) is kept for the whole baseline instead (local-service #56).
    /// </summary>
    public static readonly TimeSpan OtherFamilyRetryTtl = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long a check waits for a retried other-family read before it goes on without it. A working route answers well inside this; a
    /// black-holed one only ends at the probe's own timeout, and must not hold the gate that long every <see cref="OtherFamilyRetryTtl"/>.
    /// </summary>
    internal TimeSpan OtherFamilyRetryGrace { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The retried other-family read that outlived its check; completed when none is running. For tests to wait on.</summary>
    internal Task LateOtherFamilyRead { get; private set; } = Task.CompletedTask;

    /// <summary>Hard bound on reusing the last known direct egress after a failed re-read.</summary>
    public static readonly TimeSpan DirectMaxAge = DirectTtl + DirectTtl;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, Proof> _verified = new(StringComparer.Ordinal);
    private Proof? _proven; // the last pass, for status views
    private Proof? _heldProof; // what a held Last rests on
    private VpnExitIdentity? _lastExit;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private VpnSelfTestProbeResult? _direct;
    private DateTimeOffset _directAtUtc;
    private VpnSelfTestProbeResult? _directOtherFamily;
    private DateTimeOffset _directOtherAtUtc;
    private bool _directOtherDefinitive;
    private DateTimeOffset _directOtherFoundAtUtc; // when _directOtherFamily was last actually read

    /// <summary>The latest check (any connection), for status and diagnose views.</summary>
    public VpnEgressCheck? Last { get; private set; }

    public static VpnEgressVerdict VerdictOf(VpnEgressCheck check) =>
        check.Verified
            ? check.HeldAge is null ? VpnEgressVerdict.Verified : VpnEgressVerdict.Held
            : check.Reason is SameAddressReason or SameNetworkReason or NotProviderExitReason
                ? VpnEgressVerdict.Refused
                : VpnEgressVerdict.NotChecked;

    /// <summary>
    /// The latest check for status views. Null when there is none, or when it is a pass for an exit that is no longer the current one
    /// (<paramref name="currentExit"/>, from <see cref="VpnSession.ExitIdentity"/> with no connection).
    /// </summary>
    public VpnEgressState? State(VpnExitIdentity? currentExit)
    {
        var check = Last;
        if (check is null || (check.Verified && _lastExit != currentExit))
        {
            return null;
        }

        // "held" is reported only while /play would allow it: inside a proof's lifetime, or after it for the codes that are held.
        if (check.HeldAge is not null
            && !(_heldProof is { } held && AgeOf(held) is { } age && age <= HoldLimit
                && (age < VerifiedTtl || IsHeldCode(check.HeldFor))))
        {
            var reason = check.HeldFor ?? UnverifiedReason;
            check = check with
            {
                Verified = false,
                HeldAge = null,
                Reason = reason,
                Error = reason + ": the earlier pass no longer allows play",
            };
        }

        var proven = _proven;
        return new VpnEgressState(check, VerdictOf(check), proven is not null && proven.Exit?.Exit == currentExit ? proven.Check.CheckedAtUtc : null);
    }

    /// <summary>
    /// The verdict /play and /v2 act on: a proof younger than <see cref="VerifiedTtl"/> for this exit, otherwise a check, which may
    /// hold an earlier pass (<see cref="HoldLimit"/>).
    /// </summary>
    /// <param name="exit">Reads which exit is live now. A proof is used and kept only while it answers the same.</param>
    public async Task<VpnEgressCheck> VerifyAsync(
        string connectionId,
        string proxyUrl,
        string? exitDevice,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken,
        Func<VpnExitIdentity?>? exit = null)
    {
        if (TryGetFreshProof(connectionId, exitDevice, exit, out var cached))
        {
            return cached.Check;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetFreshProof(connectionId, exitDevice, exit, out cached))
            {
                return cached.Check;
            }

            return await CheckAndRecordAsync(connectionId, proxyUrl, exitDevice, mode, exit, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The self-test: always checks, records the result and answers as /play would. When its check got no usable answer while /play
    /// would still use a proof for this exit without checking, that proof is reported as held.
    /// </summary>
    public async Task<VpnEgressCheck> SelfTestAsync(
        string connectionId,
        string proxyUrl,
        string? exitDevice,
        VpnEgressProbeMode mode,
        CancellationToken cancellationToken,
        Func<VpnExitIdentity?>? exit = null)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var check = await CheckAndRecordAsync(connectionId, proxyUrl, exitDevice, mode, exit, cancellationToken).ConfigureAwait(false);
            return !check.Verified && TryGetFreshProof(connectionId, exitDevice, exit, out var proof)
                ? Hold(connectionId, proof, check)
                : check;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Reports the pass <paramref name="proof"/> as held in place of <paramref name="unanswered"/>. Called with the gate held.</summary>
    private VpnEgressCheck Hold(string connectionId, Proof standing, VpnEgressCheck unanswered)
    {
        var proof = standing.Check;
        var age = AgeOf(standing) ?? TimeSpan.Zero;
        var held = proof with { HeldAge = age, HeldFor = unanswered.Reason };
        Last = held;
        _heldProof = standing;
        _lastExit = standing.Exit?.Exit;
        logger.LogWarning(
            "VPN EGRESS HELD for connection {Connection} via exit device {ExitDevice}: the check got no usable answer ({Error}). Play is allowed on the pass from {Age}s ago (limit {Limit} minutes)",
            connectionId,
            proof.ExitDevice ?? "(unknown)",
            unanswered.Error,
            (int)age.TotalSeconds,
            (int)HoldLimit.TotalMinutes);
        return held;
    }
    /// <summary>Runs one check and applies it to the proofs. Called with the gate held.</summary>
    private async Task<VpnEgressCheck> CheckAndRecordAsync(
        string connectionId,
        string proxyUrl,
        string? exitDevice,
        VpnEgressProbeMode mode,
        Func<VpnExitIdentity?>? exit,
        CancellationToken cancellationToken)
    {
        var before = exit?.Invoke();
        var stamp = _time.GetTimestamp();
        var check = await CheckCoreAsync(proxyUrl, exitDevice, mode, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var after = exit?.Invoke();
        // An exit that cannot be named is not an unchanged one.
        var sameExit = exit is null || (before is not null && before == after);
        if (check.Verified && !sameExit)
        {
            const string changed = UnverifiedReason + ": the VPN exit changed, or was not live, while it was being checked";
            check = check with { Verified = false, Error = changed, Reason = UnverifiedReason };
        }

        Last = check;
        _lastExit = after?.Exit;
        var directAge = check.DirectAgeSeconds is { } age ? age + "s" : "?";
        var directStale = check.DirectStale ? " STALE (reused after a failed re-read)" : string.Empty;
        // There is one exit: an address seen through it that is not a proof's address makes that proof stale, whoever holds it.
        if (check.Ip is not null)
        {
            foreach (var other in _verified.Where(p => !SameIp(p.Value.Check.Ip, check.Ip)).ToArray())
            {
                _verified.TryRemove(other);
            }

            if (_proven is not null && !SameIp(_proven.Check.Ip, check.Ip))
            {
                _proven = null;
            }
        }

        if (check.Verified)
        {
            var proof = new Proof(check, after, stamp);
            _verified[connectionId] = proof;
            _proven = proof;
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
            return check;
        }

        if (VerdictOf(check) == VpnEgressVerdict.Refused)
        {
            // There is one exit: what is wrong with it is wrong for every connection that holds a proof.
            _verified.Clear();
            _proven = null;
        }

        // Only an unanswered lookup is held over, and only for an exit that stayed the same while it was checked.
        if (sameExit
            && IsHeldCode(check.Reason)
            && TryGetProof(connectionId, exitDevice, HoldLimit, exit, out var standing))
        {
            return Hold(connectionId, standing, check);
        }

        logger.LogError(
            "VPN EGRESS NOT VERIFIED for connection {Connection} via exit device {ExitDevice}: {Error}. Seen {Ip} country={Country} asn={Asn} asnSource={AsnSource}; host direct egress {DirectIp} country={DirectCountry} asn={DirectAsn} read {DirectAge} ago{DirectStale}. This check does not allow play (fail closed).",
            connectionId,
            exitDevice ?? "(unknown)",
            check.Error,
            check.Ip ?? "?",
            check.Country ?? "?",
            check.Asn ?? "?",
            check.AsnSource ?? "?",
            check.DirectIp ?? "?",
            check.DirectCountry ?? "?",
            check.DirectAsn ?? "?",
            directAge,
            directStale);
        return check;
    }
    /// <summary>
    /// The verdict of one check alone: probes through the proxy, compares with the host and judges, but reads and writes no proof,
    /// sets no <see cref="Last"/> and logs no refusal.
    /// </summary>
    public async Task<VpnEgressCheck> EvaluateAsync(string proxyUrl, string? exitDevice, VpnEgressProbeMode mode, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CheckCoreAsync(proxyUrl, exitDevice, mode, _time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<VpnEgressCheck> CheckCoreAsync(string proxyUrl, string? exitDevice, VpnEgressProbeMode mode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // The host's own address has a bounded share of the time, and the exit what is left: never less than its own share.
        var started = _time.GetTimestamp();
        var directBudget = _direct is { Ok: true } && now - _directAtUtc < DirectMaxAge ? DirectRefreshBudget : DirectFirstBudget;
        DirectBaseline direct;
        using (var hostLimit = new CancellationTokenSource(directBudget, _time))
        using (var hostToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hostLimit.Token))
        {
            try
            {
                direct = await DirectAsync(now, hostToken.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (hostLimit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                direct = ReusableDirect(now);
            }
        }

        var left = CheckBudget - _time.GetElapsedTime(started);
        using var budget = new CancellationTokenSource(left > CheckBudget - directBudget ? left : CheckBudget - directBudget, _time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        var proxy = new Uri(proxyUrl);

        async Task<VpnSelfTestProbeResult> ExitAsync(VpnEgressProbeMode asked)
        {
            try
            {
                return await probe.ProbeAsync(proxy, asked, bounded.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                return new VpnSelfTestProbeResult(false, true, null, null, null, null, "the check took longer than " + (int)CheckBudget.TotalSeconds + " s");
            }
        }

        // Side by side, so that a lookup which is slow or unanswered does not take the other's time.
        var genericRead = ExitAsync(VpnEgressProbeMode.Generic);
        var providerRead = mode == VpnEgressProbeMode.ProviderExitAssert ? ExitAsync(VpnEgressProbeMode.ProviderExitAssert) : null;
        await Task.WhenAll(genericRead, providerRead ?? genericRead).ConfigureAwait(false);
        var generic = await genericRead.ConfigureAwait(false);
        var provider = providerRead is null ? null : await providerRead.ConfigureAwait(false);
        return Judge(
            generic,
            provider,
            direct.Result,
            exitDevice,
            _time.GetUtcNow(),
            direct.ReadAtUtc,
            direct.Stale,
            providerRequired: mode == VpnEgressProbeMode.ProviderExitAssert,
            directOtherFamily: direct.OtherFamily,
            otherFamilyUnread: direct.OtherFamilyUnread);
    }

    /// <summary>Forget a connection's proof (its tunnel went away or changed exit).</summary>
    public void Forget(string connectionId) => _verified.TryRemove(connectionId, out _);

    private static bool IsHeldCode(string? reason) => reason is UnverifiedReason or ProviderUnavailableReason;

    /// <summary>
    /// How old a proof is: the longer of the wall clock's answer and the monotonic one's (which stops while a machine sleeps). Null
    /// when the wall clock is before the check, which is no age to act on.
    /// </summary>
    private TimeSpan? AgeOf(Proof proof)
    {
        var wall = _time.GetUtcNow() - proof.Check.CheckedAtUtc;
        if (wall < TimeSpan.Zero)
        {
            return null;
        }

        var elapsed = _time.GetElapsedTime(proof.Stamp);
        return elapsed > wall ? elapsed : wall;
    }

    /// <summary>A proof young enough to be used without checking.</summary>
    private bool TryGetFreshProof(string connectionId, string? exitDevice, Func<VpnExitIdentity?>? exit, out Proof proof) =>
        TryGetProof(connectionId, exitDevice, VerifiedTtl, exit, out proof) && AgeOf(proof) < VerifiedTtl;

    /// <summary>The connection's proof for the current exit, no older than <paramref name="limit"/>. One for another exit is dropped.</summary>
    private bool TryGetProof(string connectionId, string? exitDevice, TimeSpan limit, Func<VpnExitIdentity?>? exit, out Proof proof)
    {
        proof = null!;
        if (!_verified.TryGetValue(connectionId, out var held))
        {
            return false;
        }

        if (exit is not null && (exit() is not { } current || current != held.Exit))
        {
            _verified.TryRemove(connectionId, out _); // another exit, claim or tunnel socket
            return false;
        }

        if (AgeOf(held) is not { } age || age > limit || !string.Equals(held.Check.ExitDevice, exitDevice, StringComparison.Ordinal))
        {
            return false;
        }

        proof = held;
        return true;
    }

    /// <summary>The last good direct egress while it may still be reused, otherwise none.</summary>
    private DirectBaseline ReusableDirect(DateTimeOffset now) =>
        _direct is { Ok: true } && now - _directAtUtc < DirectMaxAge
            ? new DirectBaseline(_direct, _directAtUtc, Stale: true, _directOtherFamily, OtherFamilyUnread)
            : new DirectBaseline(null, null, Stale: false);

    internal static VpnEgressCheck Judge(
        VpnSelfTestProbeResult generic,
        VpnSelfTestProbeResult? provider,
        VpnSelfTestProbeResult? direct,
        string? exitDevice,
        DateTimeOffset now,
        DateTimeOffset? directReadAtUtc = null,
        bool directStale = false,
        bool providerRequired = false,
        VpnSelfTestProbeResult? directOtherFamily = null,
        bool otherFamilyUnread = false)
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
            return Result(false, provider.Error ?? "egress IP is not a VPN exit", NotProviderExitReason);
        }

        if (string.IsNullOrWhiteSpace(ip))
        {
            // No echo came back, so the exit cannot be proven. The echo host may be down, but the
            // guard cannot tell that apart from a leak, so play is refused until a recheck succeeds.
            return Result(false, UnverifiedReason + ": no IP echo came back through the VPN proxy: " + (generic.Error ?? provider?.Error ?? "unknown"), UnverifiedReason);
        }

        if (!TryGlobalAddress(ip, out _))
        {
            // The echo answered something that is not a public address ("rate limited", a private or loopback address):
            // that is no evidence of where traffic leaves, and a non-address is not "a different IP" for the hybrid rule.
            return Result(false, UnverifiedReason + ": the IP echo through the VPN did not answer a public IP address", UnverifiedReason);
        }

        if (direct is not { Ok: true })
        {
            // Without this host's direct egress there is nothing to compare against, so a pass
            // would be a claim without evidence.
            return Result(false, BaselineUnavailableReason + ": this host's direct egress is unknown, so the VPN egress cannot be compared with it", BaselineUnavailableReason);
        }

        if (!TryNormalize(direct.Ip, out _))
        {
            return Result(false, BaselineUnavailableReason + ": this host's direct egress did not answer an IP address, so the VPN egress cannot be compared with it", BaselineUnavailableReason);
        }

        if (SameIp(direct.Ip, ip) || (provider?.Ok == true && SameIp(direct.Ip, provider.Ip)))
        {
            return Result(false, "egress IP through the VPN equals this host's direct IP " + direct.Ip, SameAddressReason);
        }

        if (directOtherFamily is { Ok: true } other && (SameIp(other.Ip, ip) || (provider?.Ok == true && SameIp(other.Ip, provider.Ip))))
        {
            // A dual-stack host: the exit sits on the host's real address in the family the first echo did not answer in (#43).
            return Result(false, "egress IP through the VPN equals this host's direct IP " + other.Ip, SameAddressReason);
        }

        if (otherFamilyUnread && direct.FromFallbackSite && (OtherFamily(direct.Ip, ip) || (provider?.Ok == true && OtherFamily(direct.Ip, provider.Ip))))
        {
            // The host's address came from a fallback check site, which may serve one IP family only, and the host's address in the
            // exit's family is unknown. The first site not answering must not drop that comparison (#112).
            return Result(false, BaselineUnavailableReason + ": this host's direct egress in the VPN exit's IP family is unknown, so the VPN egress cannot be compared with it", BaselineUnavailableReason);
        }

        if (!generic.Ok)
        {
            // Provider-only path: the generic echo did not run, so the country and network of the
            // VPN side were never compared with this host. Refused until the policy is decided.
            return Result(false, NetworkUnknownReason + ": the generic IP echo through the VPN did not run (provider-only path), so the host network comparison could not run", NetworkUnknownReason);
        }

        // When the two answers came from different check sites, their countries come from two location databases that may
        // disagree about one address, so the network alone decides (#112).
        if (!string.IsNullOrWhiteSpace(direct.Asn)
            && string.Equals(direct.Asn, generic.Asn, StringComparison.OrdinalIgnoreCase)
            && (direct.FromFallbackSite != generic.FromFallbackSite || SameCountry(direct, generic)))
        {
            return Result(false, "egress through the VPN is in this host's own country and network (" + direct.Country + ", " + direct.Asn + ")", SameNetworkReason);
        }

        if (string.IsNullOrWhiteSpace(generic.Asn) && string.IsNullOrWhiteSpace(direct.Asn))
        {
            // Neither network is known, so neither the network comparison nor the hybrid rule below has anything to rest on.
            return Result(false, ExitNetworkUnknownReason + ": no network (ASN) is known for the VPN exit address or for this host, so the host network comparison could not run", ExitNetworkUnknownReason);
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

    private static bool OtherFamily(string? a, string? b) =>
        TryNormalize(a, out var x) && TryNormalize(b, out var y) && x.AddressFamily != y.AddressFamily;

    /// <summary>The same address, however it is written (IPv6 spellings, IPv4-mapped IPv6, scope ids). Text that is not an address is never "the same" as anything.</summary>
    internal static bool SameIp(string? a, string? b) =>
        TryNormalize(a, out var x) && TryNormalize(b, out var y) && x.Equals(y);

    /// <summary>Parses an address, maps IPv4-mapped IPv6 to IPv4 and drops an IPv6 scope id, so equal addresses compare equal.</summary>
    internal static bool TryNormalize(string? text, out System.Net.IPAddress address)
    {
        address = System.Net.IPAddress.None;
        if (!System.Net.IPAddress.TryParse(text, out var parsed))
        {
            return false;
        }

        if (parsed.IsIPv4MappedToIPv6)
        {
            parsed = parsed.MapToIPv4();
        }
        else if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
        {
            parsed = new System.Net.IPAddress(parsed.GetAddressBytes());
        }

        address = parsed;
        return true;
    }

    /// <summary>A routable unicast address: not loopback, private, CGNAT, link-local, unique-local, multicast or unspecified (after normalising).</summary>
    internal static bool TryGlobalAddress(string? text, out System.Net.IPAddress address)
    {
        if (!TryNormalize(text, out address))
        {
            return false;
        }

        if (System.Net.IPAddress.IsLoopback(address) || address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any)
            || address.IsIPv6Multicast || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal)
        {
            return false;
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168));
        }

        return true;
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
    private sealed record DirectBaseline(
        VpnSelfTestProbeResult? Result,
        DateTimeOffset? ReadAtUtc,
        bool Stale,
        VpnSelfTestProbeResult? OtherFamily = null,
        bool OtherFamilyUnread = false);

    /// <summary>The other family was neither read nor definitively absent.</summary>
    private bool OtherFamilyUnread => _directOtherFamily is null && !_directOtherDefinitive;

    /// <summary>
    /// The host's real address in the IP family the first echo did NOT answer in, or null when the host has none there (or it could not
    /// be read): a host with no route in that family has nothing to compare, which must not refuse an exit in that family.
    /// </summary>
    private async Task<(VpnSelfTestProbeResult? Address, bool Definitive)> OtherFamilyAsync(VpnSelfTestProbeResult direct, CancellationToken cancellationToken)
    {
        if (!TryNormalize(direct.Ip, out var address))
        {
            return (null, false);
        }

        var other = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? System.Net.Sockets.AddressFamily.InterNetworkV6
            : System.Net.Sockets.AddressFamily.InterNetwork;
        var result = await probe.ProbeDirectAsync(other, cancellationToken).ConfigureAwait(false);
        if (result.Ok && TryNormalize(result.Ip, out var otherAddress) && otherAddress.AddressFamily == other)
        {
            return (result, false);
        }

        // A baseline from a fallback site means the first site did not answer this host, so "no address in this family" may only be
        // what is left of the list (a site with no address in the family): it proves nothing about the host (#112).
        return (null, !direct.FromFallbackSite && !result.Ok && result.NoAddressInFamily);
    }

    /// <summary>
    /// Reads the other family again. The read is not tied to the request: it is waited for only <see cref="OtherFamilyRetryGrace"/>, and
    /// one that takes longer finishes on its own (<see cref="ApplyLateOtherFamilyAsync"/>). Called with the gate held.
    /// </summary>
    private async Task RetryOtherFamilyAsync(VpnSelfTestProbeResult direct, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var read = OtherFamilyAsync(direct, CancellationToken.None);
        if (await Task.WhenAny(read, Task.Delay(OtherFamilyRetryGrace, _time, cancellationToken)).ConfigureAwait(false) != read)
        {
            _directOtherAtUtc = now;
            LateOtherFamilyRead = ApplyLateOtherFamilyAsync(read, direct);
            cancellationToken.ThrowIfCancellationRequested();
            return;
        }

        var found = await read.ConfigureAwait(false);
        _directOtherFamily = found.Address;
        _directOtherDefinitive = found.Definitive;
        _directOtherAtUtc = now;
        _directOtherFoundAtUtc = now;
    }

    private async Task ApplyLateOtherFamilyAsync(Task<(VpnSelfTestProbeResult? Address, bool Definitive)> read, VpnSelfTestProbeResult direct)
    {
        try
        {
            var found = await read.ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(_direct, direct))
                {
                    return; // a newer baseline has read the other family itself
                }

                _directOtherFamily = found.Address;
                _directOtherDefinitive = found.Definitive;
                _directOtherFoundAtUtc = _directOtherAtUtc;
                if (found.Address is not null)
                {
                    // Proofs given meanwhile compared one family only: every connection is checked again, against both.
                    _verified.Clear();
                }
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Reading the host's other-family address failed; it is read again later");
        }
    }

    private async Task<DirectBaseline> DirectAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_directOtherFamily is not null && now - _directOtherFoundAtUtc >= DirectMaxAge)
        {
            _directOtherFamily = null; // kept over failed reads for as long as a baseline may be reused, no longer
        }

        if (_direct is { Ok: true } && now - _directAtUtc < DirectTtl)
        {
            if (_directOtherFamily is null && !_directOtherDefinitive && now - _directOtherAtUtc >= OtherFamilyRetryTtl && LateOtherFamilyRead.IsCompleted)
            {
                // Nothing was found in the other family last time: look again sooner than the baseline expires, so a one-off failure
                // is not trusted for the whole baseline TTL.
                await RetryOtherFamilyAsync(_direct, now, cancellationToken).ConfigureAwait(false);
            }

            return new DirectBaseline(_direct, _directAtUtc, Stale: false, _directOtherFamily, OtherFamilyUnread);
        }

        var direct = await probe.ProbeAsync(null, VpnEgressProbeMode.Generic, cancellationToken).ConfigureAwait(false);
        if (direct.Ok)
        {
            // The other family is read BEFORE anything is cached: if that read is cancelled or throws, no fresh baseline is left behind
            // next to an old (or missing) other-family address, which would let an exit on the host's real other-family address pass.
            var otherFamily = await OtherFamilyAsync(direct, cancellationToken).ConfigureAwait(false);
            // A read that got nothing and proves nothing does not discard the address already known in that family.
            if (otherFamily.Address is not null || otherFamily.Definitive || !OtherFamily(_directOtherFamily?.Ip, direct.Ip))
            {
                _directOtherFamily = otherFamily.Address;
                _directOtherFoundAtUtc = now;
            }

            _direct = direct;
            _directAtUtc = now;
            _directOtherDefinitive = otherFamily.Definitive;
            _directOtherAtUtc = now;
            logger.LogInformation(
                "Host direct egress (for VPN leak checks): {Ip} country={Country} asn={Asn} ({AsnOrg})",
                direct.Ip,
                direct.Country ?? "?",
                direct.Asn ?? "?",
                direct.AsnOrg ?? "?");
            return new DirectBaseline(direct, now, Stale: false, _directOtherFamily, OtherFamilyUnread);
        }

        logger.LogWarning("Host direct egress could not be read ({Error}); VPN leak check reuses the last known value for up to {Minutes} minutes", direct.Error, (int)DirectMaxAge.TotalMinutes);
        return ReusableDirect(now);
    }

    private sealed record Proof(VpnEgressCheck Check, VpnExitIdentity? Exit, long Stamp);
}
