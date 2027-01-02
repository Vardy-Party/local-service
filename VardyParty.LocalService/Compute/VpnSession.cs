using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace VardyParty.LocalService.Compute;

/// <summary>Reasons <see cref="VpnPublicStatus.ReleaseReason"/> can carry.</summary>
public static class VpnReleaseReasons
{
    /// <summary>
    /// LocalService released the claim because an owner that had been seen connected
    /// stayed gone for <see cref="VpnSession.OwnerGoneGrace"/>. Not a user switch-off.
    /// </summary>
    public const string OwnerGone = "owner-gone";
}

/// <summary>What <see cref="VpnSession.ExitState"/> found: the stored profile and whether its exit is live.</summary>
public enum VpnExitState
{
    /// <summary>No profile has ever been stored on this local-service.</summary>
    Missing,

    /// <summary>A sealed profile exists but cannot be read.</summary>
    Unreadable,

    /// <summary>A profile is stored but no Client holds it (VPN off).</summary>
    Disabled,

    /// <summary>A Client holds the profile but its exit is not live (owner not ready, or its tunnel dropped).</summary>
    EnabledNotReady,

    /// <summary>A Client holds the profile and its tunnel is the live exit.</summary>
    Ready
}

/// <summary>
/// Which exit a check went through: the profile's server key and endpoint, the claim on it, the exit owner's tunnel socket and the
/// asking connection's. A proof belongs to one of these and is dropped when any part changes (local-service #116).
/// </summary>
public sealed record VpnExitIdentity(string ServerKey, string Endpoint, long Claim, long? OwnerTunnel, long? Tunnel)
{
    /// <summary>The exit alone, whichever connection asks.</summary>
    public VpnExitIdentity Exit => this with { Tunnel = null };
}

/// <summary>
/// The VPN state clients poll. <see cref="ReleaseReason"/> and <see cref="ReleasedAtUtc"/>
/// are additive and defaulted (old clients ignore them): they are set only while the
/// claim was last ended by LocalService itself (see <see cref="VpnReleaseReasons"/>),
/// so a client can tell that from the user switching the VPN off. They are in memory
/// and cleared by the next import, enable, disable or delete.
/// </summary>
public sealed record VpnPublicStatus(
    bool Enabled,
    bool HasProfile,
    bool ExitReady,
    string? ExitDevice,
    string? ServerLabel,
    string? ListenHost,
    int? ListenPort,
    string? TunnelToken,
    bool Unreadable,
    string? ReleaseReason = null,
    DateTimeOffset? ReleasedAtUtc = null,
    bool OwnerKeepsKey = false,
    string? ExitCertSha256 = null);

/// <summary>
/// The one live Mullvad profile. LocalService orchestrates exclusivity: while a
/// Client owns a ready WireGuard exit, <see cref="TryImport"/> and
/// <see cref="TryEnable"/> refuse other Clients unless <c>takeover</c> is set,
/// so a second Client cannot start another process on the same Mullvad key.
/// A sealed file that cannot be read blocks playback instead of looking like VPN off.
/// <see cref="ExitReady"/> requires the exit owner's tunnel to be connected: the
/// service records the owner's connection id when the owner marks itself ready
/// (<see cref="TryMarkExitReady"/>) and forgets readiness as soon as that tunnel
/// drops.
/// <para>
/// Stale-claim release. Only a claim whose owner was seen connected (marked ready
/// with a live tunnel) and then lost is ever released by a timer: after
/// <see cref="OwnerGoneGrace"/> the claim is disabled (conf kept) so another Client
/// can reclaim it without takeover. The release also lets playback leave on the
/// normal network, which is why it applies only after an owner was really seen.
/// A claim that no owner has been seen for (a fresh enable that is still coming up,
/// or one persisted before a LocalService or PC restart) is never released by a
/// timer: it stays Enabled, the playback gate keeps answering 503, and it ends only
/// on takeover by another device, or an explicit disable or delete (another device
/// without takeover gets <see cref="ExitInUseError"/>).
/// "Owner seen" is tracked per claim, not per process.
/// </para>
/// <para>
/// Reads (<see cref="Enabled"/>, <see cref="RequiresExit"/>, <see cref="ExitReady"/>,
/// <see cref="ProfileUnreadable"/>, <see cref="Status"/>) never change state. The
/// release happens in one place, <see cref="SweepStaleClaim"/>, which the
/// <c>VpnClaimSweeper</c> hosted service calls on a timer and every mutating entry
/// point calls first. A timer sweep returns without reading the store when no owner
/// has been seen for the current claim. A failed save during release is logged and the claim is kept.
/// Grace is measured with the monotonic <see cref="TimeProvider.GetTimestamp"/>.
/// </para>
/// The stored conf is not handed out by <see cref="Status"/>; the fetch
/// endpoint for a device that is about to run the tunnel reads it via
/// <see cref="TryReadConf"/>.
/// </summary>
public sealed class VpnSession(
    VpnProfileStore store,
    VpnTunnelHub hub,
    ILogger<VpnSession> logger,
    TimeProvider? time = null)
{
    public const string TunnelTokenHeader = "X-Vardy-Tunnel-Token";

    /// <summary>Returned by import/enable when another Client already holds a live exit.</summary>
    public const string ExitInUseError = "exit profile is in use";

    /// <summary>
    /// How long an Enabled claim whose owner was seen connected may stay without a
    /// live owner tunnel before LocalService releases it (keeps conf). Covers owner
    /// WebSocket blips. Never applied to a claim no owner has been seen for.
    /// </summary>
    public static readonly TimeSpan OwnerGoneGrace = TimeSpan.FromSeconds(30);

    /// <summary>Minimum gap between two "could not save the release" error logs.</summary>
    public static readonly TimeSpan SaveFailureLogInterval = TimeSpan.FromMinutes(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private bool _exitReady;
    private string? _ownerConnectionId;
    private long _claim; // a new number wherever a claim begins or ends

    // Per-claim state; reset by EndClaimUnlocked wherever a claim begins or ends.
    private bool _claimOwnerSeen;
    private long? _ownerGoneSinceTimestamp;
    private bool _loggedUnseenHold;

    private long? _lastSaveFailureLogTimestamp;
    private string? _releaseReason;
    private DateTimeOffset? _releasedAtUtc;

    public bool ProfileUnreadable
    {
        get
        {
            lock (_gate)
            {
                return store.Read().Unreadable;
            }
        }
    }

    /// <summary>
    /// The state of the stored profile and its exit, from one lock and one read of the store, so a
    /// decision built on it cannot mix two answers while a profile is written or deleted.
    /// </summary>
    public VpnExitState ExitState()
    {
        lock (_gate)
        {
            var read = store.Read();
            if (read.Unreadable)
            {
                return VpnExitState.Unreadable;
            }

            if (read.Profile is null)
            {
                return VpnExitState.Missing;
            }

            if (!read.Profile.Enabled)
            {
                return VpnExitState.Disabled;
            }

            return IsLiveExitUnlocked(read.Profile) ? VpnExitState.Ready : VpnExitState.EnabledNotReady;
        }
    }

    public bool Enabled
    {
        get
        {
            lock (_gate)
            {
                return store.Read().Profile?.Enabled == true;
            }
        }
    }

    /// <summary>True when /play and /v2 must not use the normal network.</summary>
    public bool RequiresExit
    {
        get
        {
            lock (_gate)
            {
                var read = store.Read();
                return read.Unreadable || read.Profile?.Enabled == true;
            }
        }
    }

    public bool ExitReady
    {
        get
        {
            lock (_gate)
            {
                return IsLiveExitUnlocked(store.Read().Profile);
            }
        }
    }

    /// <summary>
    /// True while a Client's WireGuard tunnel is the live exit (enabled + ready + owner connected).
    /// </summary>
    private bool IsLiveExitUnlocked(VpnStoredProfile? profile) =>
        _exitReady
        && profile?.Enabled == true
        && !string.IsNullOrWhiteSpace(_ownerConnectionId)
        && hub.IsConnected(_ownerConnectionId);

    /// <summary>
    /// SRV-KEY-03: a live exit whose owner is a focused key holder. Nobody may take it over;
    /// only its own token ends it. Closes the race where a client judged the claim stale and
    /// the owner came back before the takeover arrived.
    /// </summary>
    private bool IsLiveKeyHolderUnlocked(VpnStoredProfile? profile, string? presentedToken) =>
        profile?.OwnerKeepsKey == true
        && IsLiveExitUnlocked(profile)
        && !TokensMatch(profile.TunnelToken, presentedToken);

    public VpnPublicStatus Status(bool includeToken)
    {
        lock (_gate)
        {
            var read = store.Read();
            if (read.Unreadable)
            {
                return new VpnPublicStatus(
                    Enabled: false,
                    HasProfile: true,
                    ExitReady: false,
                    ExitDevice: null,
                    ServerLabel: null,
                    ListenHost: null,
                    ListenPort: null,
                    TunnelToken: null,
                    Unreadable: true,
                    ReleaseReason: _releaseReason,
                    ReleasedAtUtc: _releasedAtUtc,
                    OwnerKeepsKey: false);
            }

            var stored = read.Profile;
            var enabled = stored?.Enabled == true;
            return new VpnPublicStatus(
                enabled,
                stored is not null,
                IsLiveExitUnlocked(stored),
                stored?.DeviceName,
                stored?.ServerLabel,
                enabled ? stored!.ListenHost : null,
                enabled ? stored!.ListenPort : null,
                includeToken && enabled ? stored!.TunnelToken : null,
                false,
                _releaseReason,
                _releasedAtUtc,
                enabled && stored!.OwnerKeepsKey,
                enabled ? stored!.ExitCertSha256 : null);
        }
    }

    /// <summary>
    /// The live exit as <paramref name="connectionId"/> reaches it, or (with null) the exit alone. Null when there is no live exit,
    /// or the named connection holds no tunnel socket.
    /// </summary>
    public VpnExitIdentity? ExitIdentity(string? connectionId)
    {
        lock (_gate)
        {
            var profile = store.Read().Profile;
            if (!IsLiveExitUnlocked(profile)
                || !WireGuardProfileParser.TryParse(profile!.Conf, out var parsed, out _)
                || parsed is null)
            {
                return null;
            }

            long? tunnel = null;
            if (connectionId is not null)
            {
                tunnel = hub.TunnelId(connectionId);
                if (tunnel is null)
                {
                    return null;
                }
            }

            return new VpnExitIdentity(parsed.ServerKey, parsed.ServerLabel, _claim, hub.TunnelId(_ownerConnectionId!), tunnel);
        }
    }

    public bool TunnelTokenMatches(string? presented)
    {
        lock (_gate)
        {
            return TokensMatch(store.Read().Profile?.TunnelToken, presented);
        }
    }

    /// <summary>
    /// The single place a stale claim is released. Call it periodically and before
    /// any decision that depends on who holds the claim; it never throws.
    /// When no owner has been seen for the current claim, this returns without
    /// reading or unsealing the store: a timer is not allowed to release that claim.
    /// Mutating entry points still call <see cref="SweepUnlocked"/> with a store
    /// read they already need, so they can still log an unseen hold.
    /// </summary>
    public void SweepStaleClaim()
    {
        lock (_gate)
        {
            if (!_claimOwnerSeen)
            {
                return;
            }

            _ = SweepUnlocked(store.Read());
        }
    }

    public bool TryImport(string conf, bool takeover, out string? error)
    {
        if (!WireGuardProfileParser.TryParse(conf, out var profile, out error) || profile is null)
        {
            return false;
        }

        lock (_gate)
        {
            var read = SweepUnlocked(store.Read());
            // Refuse while another Client holds a live exit, or while the
            // profile is still enabled (owner WS blip must not open a steal).
            if ((!takeover && (IsLiveExitUnlocked(read.Profile) || read.Profile?.Enabled == true))
                || IsLiveKeyHolderUnlocked(read.Profile, presentedToken: null))
            {
                error = ExitInUseError;
                return false;
            }

            store.Save(new VpnStoredProfile(
                profile.Raw,
                profile.DeviceName,
                profile.ServerLabel,
                profile.Dns,
                Enabled: false,
                ListenHost: null,
                ListenPort: null,
                TunnelToken: null));
            EndClaimUnlocked();
            ClearReleaseUnlocked();
        }

        return true;
    }

    public bool TryEnable(string? listenHost, int listenPort, bool takeover, string? presentedToken, out string? error, bool ownerKeepsKey = false, string? exitCertSha256 = null)
    {
        error = null;
        if (!LanAddress.IsPrivateOrLinkLocal(listenHost) || !IPAddress.TryParse(listenHost, out var address))
        {
            error = "listenHost must be a LAN address";
            return false;
        }

        if (listenPort is < 1 or > 65535)
        {
            error = "listenPort is invalid";
            return false;
        }

        // A missing pin is stored as none (the exit is then not live for adopters);
        // a present one must be a SHA-256 hex digest, stored lowercase.
        string? pin = null;
        if (exitCertSha256 is not null)
        {
            if (!TryNormalizeCertPin(exitCertSha256, out pin))
            {
                error = "exitCertSha256 must be 64 hex characters";
                return false;
            }
        }

        lock (_gate)
        {
            var read = SweepUnlocked(store.Read());
            if (read.Unreadable)
            {
                error = "VPN profile is sealed but unreadable";
                return false;
            }

            if (read.Profile is null)
            {
                error = "WireGuard profile is not stored";
                return false;
            }

            // While Enabled (live exit or owner WS blip), only takeover or the
            // current tunnel token may proceed. Token-holders rotate listen
            // host/port without minting a stranger's claim; takeover mints a
            // new token. A second Client with neither is refused.
            var enabled = read.Profile.Enabled;
            if (IsLiveKeyHolderUnlocked(read.Profile, presentedToken))
            {
                error = ExitInUseError;
                return false;
            }

            if (enabled && !takeover)
            {
                if (!TokensMatch(read.Profile.TunnelToken, presentedToken))
                {
                    error = ExitInUseError;
                    return false;
                }

                store.Save(read.Profile with
                {
                    ListenHost = address.ToString(),
                    ListenPort = listenPort,
                    OwnerKeepsKey = ownerKeepsKey,
                    // Rotation takes the pin as sent: a missing one clears it rather than
                    // keeping the previous claim's pin, which would no longer match the proxy.
                    ExitCertSha256 = pin
                });
                // Rotation starts a new claim: the owner must mark ready again.
                BeginUnseenClaimUnlocked(read.Profile.DeviceName);
                return true;
            }

            var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            store.Save(read.Profile with
            {
                Enabled = true,
                ListenHost = address.ToString(),
                ListenPort = listenPort,
                TunnelToken = token,
                OwnerKeepsKey = ownerKeepsKey,
                ExitCertSha256 = pin
            });
            // Fresh enable / takeover: a new claim with no owner seen yet.
            BeginUnseenClaimUnlocked(read.Profile.DeviceName);
        }

        return true;
    }

    /// <summary>Accepts exactly 64 hex characters and returns them lowercase.</summary>
    internal static bool TryNormalizeCertPin(string value, out string? pin)
    {
        pin = null;
        if (value.Length != 64)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        pin = value.ToLowerInvariant();
        return true;
    }

    public bool TryDisable(bool takeover, string? presentedToken, out string? error)
    {
        error = null;
        lock (_gate)
        {
            var read = SweepUnlocked(store.Read());
            if (!MayReleaseClaim(read.Profile, takeover, presentedToken, out error))
            {
                return false;
            }

            if (read.Profile is not null)
            {
                store.Save(read.Profile with { Enabled = false, TunnelToken = null, OwnerKeepsKey = false, ExitCertSha256 = null });
            }

            EndClaimUnlocked();
            ClearReleaseUnlocked();
            return true;
        }
    }

    public bool TryDelete(bool takeover, string? presentedToken, out string? error)
    {
        error = null;
        lock (_gate)
        {
            var read = SweepUnlocked(store.Read());
            if (!MayReleaseClaim(read.Profile, takeover, presentedToken, out error))
            {
                return false;
            }

            store.Clear();
            EndClaimUnlocked();
            ClearReleaseUnlocked();
            return true;
        }
    }

    private bool MayReleaseClaim(VpnStoredProfile? profile, bool takeover, string? presentedToken, out string? error)
    {
        error = null;
        if (profile?.Enabled != true && !IsLiveExitUnlocked(profile))
        {
            return true;
        }

        if (TokensMatch(profile?.TunnelToken, presentedToken))
        {
            return true;
        }

        if (takeover && !IsLiveKeyHolderUnlocked(profile, presentedToken))
        {
            return true;
        }

        error = ExitInUseError;
        return false;
    }

    private VpnExitStage? _exitStage;
    private string? _exitStageToken;

    /// <summary>
    /// The exit owner's WireGuard stage (shared stage model: Android, Windows and
    /// LocalService show the same stages). Only the claim's owner, proven by the tunnel
    /// token, may set it; it belongs to that claim and vanishes when the claim ends or
    /// changes hands.
    /// </summary>
    public bool TrySetExitStage(string? stage, string? failedAt, string? reason, string? token, out string? error)
    {
        error = null;
        if (!VpnExitStage.IsKnown(stage) || (failedAt is not null && !VpnExitStage.IsKnown(failedAt)))
        {
            error = "unknown stage";
            return false;
        }

        lock (_gate)
        {
            var read = store.Read();
            if (read.Unreadable || read.Profile?.Enabled != true)
            {
                error = "vpn is off";
                return false;
            }

            if (!TokensMatch(read.Profile.TunnelToken, token))
            {
                error = "tunnel token is required";
                return false;
            }

            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
            if (trimmedReason is { Length: > 200 })
            {
                trimmedReason = trimmedReason[..200];
            }

            _exitStage = new VpnExitStage(stage!.Trim().ToLowerInvariant(), failedAt?.Trim().ToLowerInvariant(), trimmedReason, _time.GetUtcNow());
            _exitStageToken = read.Profile.TunnelToken;
            return true;
        }
    }

    /// <summary>The live claim's exit stage, or null (no claim, or not reported for this claim).</summary>
    public VpnExitStage? ExitStage
    {
        get
        {
            lock (_gate)
            {
                var read = store.Read();
                if (_exitStage is null || read.Unreadable || read.Profile?.Enabled != true
                    || !TokensMatch(read.Profile.TunnelToken, _exitStageToken))
                {
                    return null;
                }

                return _exitStage;
            }
        }
    }

    /// <summary>
    /// The address to try before <paramref name="connectionId"/> may be marked ready, or null when a ready call would not claim
    /// the exit anyway (VPN off, wrong token, or its tunnel is not open). Never changes state.
    /// </summary>
    public VpnExitEndpoint? ReadyProbeTarget(string? token, string? connectionId)
    {
        lock (_gate)
        {
            var profile = store.Read().Profile;
            return profile is { Enabled: true, ListenHost: { } host, ListenPort: { } port }
                && TokensMatch(profile.TunnelToken, token)
                && !string.IsNullOrWhiteSpace(connectionId)
                && hub.IsConnected(connectionId)
                    ? new VpnExitEndpoint(host, port)
                    : null;
        }
    }

    /// <param name="probed">
    /// When given, the address the service tried to connect to. With <paramref name="ready"/>, a claim that has moved to another
    /// one since is not marked ready. Without it the connection failed: an owner whose tunnel is open is not a gone owner, so
    /// the claim goes back to having none seen and no timer releases it.
    /// </param>
    public bool TryMarkExitReady(bool ready, string? token, string? connectionId, out string? error, VpnExitEndpoint? probed = null)
    {
        error = null;
        lock (_gate)
        {
            var read = SweepUnlocked(store.Read());
            if (read.Unreadable)
            {
                ClearOwnerUnlocked();
                error = "VPN profile is sealed but unreadable";
                return false;
            }

            if (read.Profile?.Enabled != true)
            {
                ClearOwnerUnlocked();
                error = "vpn is off";
                return false;
            }

            if (!TokensMatch(read.Profile.TunnelToken, token))
            {
                error = "tunnel token is required";
                return false;
            }

            if (ready)
            {
                if (string.IsNullOrWhiteSpace(connectionId) || !hub.IsConnected(connectionId)
                    || (probed is { } proven && proven != new VpnExitEndpoint(read.Profile.ListenHost ?? "", read.Profile.ListenPort ?? 0)))
                {
                    // Marked ready before the owner's own tunnel was up: keep
                    // the announcement not-ready (the caller sends ready again
                    // once its websocket is open), never claim it. "Seen" is
                    // kept for a claim that already had an owner.
                    ClearOwnerUnlocked();
                    return true;
                }

                _ownerConnectionId = connectionId;
                _exitReady = true;
                _claimOwnerSeen = true;
                NoteOwnerBackUnlocked(read.Profile);
                return true;
            }

            // Explicit negative: forget any owner (keeps "seen" for blip handling).
            ClearOwnerUnlocked();
            if (probed is not null && !string.IsNullOrWhiteSpace(connectionId) && hub.IsConnected(connectionId))
            {
                _claimOwnerSeen = false;
                _ownerGoneSinceTimestamp = null;
            }

            return true;
        }
    }

    /// <summary>
    /// The unsealed conf for the one stored profile, for a signed-in device
    /// that is about to run the tunnel itself (e.g. Android TV, which cannot
    /// take a file). Callers must not log <see langword="conf"/>: it holds the
    /// WireGuard private key. Returns false with an error when the profile is
    /// sealed but unreadable, or when none is stored.
    /// </summary>
    public bool TryReadConf(out string? conf, out string? error)
    {
        lock (_gate)
        {
            var read = store.Read();
            if (read.Unreadable)
            {
                conf = null;
                error = "VPN profile is sealed but unreadable";
                return false;
            }

            if (read.Profile is null)
            {
                conf = null;
                error = "WireGuard profile is not stored";
                return false;
            }

            conf = read.Profile.Conf;
            error = null;
            return true;
        }
    }

    /// <summary>
    /// Runs the release rules against one read of the store and returns the
    /// profile state after them (the input unchanged when nothing was released).
    /// </summary>
    private VpnProfileRead SweepUnlocked(VpnProfileRead read)
    {
        var profile = read.Profile;
        if (profile?.Enabled != true)
        {
            _ownerGoneSinceTimestamp = null;
            return read;
        }

        if (IsLiveExitUnlocked(profile))
        {
            NoteOwnerBackUnlocked(profile);
            return read;
        }

        if (!_claimOwnerSeen)
        {
            // Never released by a timer: a restart, a slow LAN or a TV that is
            // still updating must not make LocalService end the client's VPN.
            LogUnseenHoldUnlocked(profile.DeviceName);

            return read;
        }

        if (_ownerGoneSinceTimestamp is not long since)
        {
            _ownerGoneSinceTimestamp = _time.GetTimestamp();
            logger.LogInformation(
                "VPN claim by {ExitDevice}: owner tunnel lost; releasing in {GraceSeconds:0}s unless it returns",
                profile.DeviceName,
                OwnerGoneGrace.TotalSeconds);
            return read;
        }

        var gone = _time.GetElapsedTime(since);
        if (gone < OwnerGoneGrace)
        {
            return read;
        }

        var released = profile with
        {
            Enabled = false,
            ListenHost = null,
            ListenPort = null,
            TunnelToken = null,
            OwnerKeepsKey = false,
            ExitCertSha256 = null
        };
        try
        {
            store.Save(released);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or CryptographicException or InvalidOperationException)
        {
            // Degrade to "claim still held": keep the claim and the clock so the next sweep retries.
            LogReleaseSaveFailedUnlocked(profile, ex);
            return read;
        }

        EndClaimUnlocked();
        _releaseReason = VpnReleaseReasons.OwnerGone;
        _releasedAtUtc = _time.GetUtcNow();
        logger.LogWarning(
            "VPN claim by {ExitDevice} released by LocalService: owner tunnel gone for {GoneSeconds:0}s (grace {GraceSeconds:0}s); conf kept",
            profile.DeviceName,
            gone.TotalSeconds,
            OwnerGoneGrace.TotalSeconds);
        return new VpnProfileRead(released, false);
    }

    private void NoteOwnerBackUnlocked(VpnStoredProfile profile)
    {
        if (_ownerGoneSinceTimestamp is not long since)
        {
            return;
        }

        _ownerGoneSinceTimestamp = null;
        logger.LogInformation(
            "VPN claim by {ExitDevice}: owner tunnel back after {GoneSeconds:0}s",
            profile.DeviceName,
            _time.GetElapsedTime(since).TotalSeconds);
    }

    private void LogReleaseSaveFailedUnlocked(VpnStoredProfile profile, Exception ex)
    {
        var now = _time.GetTimestamp();
        if (_lastSaveFailureLogTimestamp is long last
            && _time.GetElapsedTime(last, now) < SaveFailureLogInterval)
        {
            return;
        }

        _lastSaveFailureLogTimestamp = now;
        logger.LogError(
            ex,
            "VPN claim by {ExitDevice} could not be released ({Failure}); keeping the claim and retrying",
            profile.DeviceName,
            ex.GetType().Name);
    }

    /// <summary>A new enabled claim whose owner has not marked ready yet.</summary>
    private void BeginUnseenClaimUnlocked(string exitDevice)
    {
        EndClaimUnlocked();
        ClearReleaseUnlocked();
        LogUnseenHoldUnlocked(exitDevice);
    }

    private void LogUnseenHoldUnlocked(string exitDevice)
    {
        if (_loggedUnseenHold)
        {
            return;
        }

        _loggedUnseenHold = true;
        logger.LogInformation(
            "VPN claim by {ExitDevice} has no owner seen in this claim; holding it with no time limit (released only by takeover, disable or delete)",
            exitDevice);
    }

    /// <summary>Forgets the owner's tunnel, keeping the per-claim "seen" and grace-clock state.</summary>
    private void ClearOwnerUnlocked()
    {
        if (_exitReady || _ownerConnectionId is not null)
        {
            _claim++; // not ready and ready again is not an unchanged exit
        }

        _exitReady = false;
        _ownerConnectionId = null;
    }

    /// <summary>A claim begins or ends: drop the owner and all per-claim release state.</summary>
    private void EndClaimUnlocked()
    {
        ClearOwnerUnlocked();
        _claim++;
        _claimOwnerSeen = false;
        _ownerGoneSinceTimestamp = null;
        _loggedUnseenHold = false;
    }

    private void ClearReleaseUnlocked()
    {
        _releaseReason = null;
        _releasedAtUtc = null;
    }

    internal static bool TokensMatch(string? expected, string? presented)
    {
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(presented))
        {
            return false;
        }

        var left = Encoding.UTF8.GetBytes(expected);
        var right = Encoding.UTF8.GetBytes(presented);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }
}

/// <summary>
/// One WireGuard stage reported by the exit device. Wire names match the client's
/// VpnStageWire: config, tunnel-up, handshake-initiated, handshake-complete,
/// verifying-traffic, connected, failed, off.
/// </summary>
public sealed record VpnExitStage(string Stage, string? FailedAt, string? Reason, DateTimeOffset AtUtc)
{
    public static readonly IReadOnlyList<string> Names =
    [
        "off", "config", "tunnel-up", "handshake-initiated", "handshake-complete", "verifying-traffic", "connected", "failed"
    ];

    public static bool IsKnown(string? stage) =>
        stage is not null && Names.Contains(stage.Trim().ToLowerInvariant());
}
