using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class VpnSessionStaleClaimTests
{
    private const string ListenHost = "192.168.55.20";
    private static readonly TimeSpan OneHour = TimeSpan.FromHours(1);

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Status_WhenOwnerDisconnects_KeepsEnabledDuringGrace()
    {
        // Arrange
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);

        // Act — still within grace
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: false);

        // Assert
        Assert.NotNull(token);
        Assert.True(status.Enabled);
        Assert.False(status.ExitReady);
        Assert.False(harness.Session.TryImport(SampleConf(2), takeover: false, out var error));
        Assert.Equal(VpnSession.ExitInUseError, error);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Sweep_WhenSeenOwnerGonePastGrace_ReleasesEnabledKeepsConfAndSaysWhy()
    {
        // Arrange
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim(); // start grace

        // Act
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: false);

        // Assert
        Assert.False(status.Enabled);
        Assert.True(status.HasProfile);
        Assert.False(status.ExitReady);
        Assert.Null(status.TunnelToken);
        Assert.Equal(VpnReleaseReasons.OwnerGone, status.ReleaseReason);
        Assert.Equal(harness.Time.GetUtcNow(), status.ReleasedAtUtc);
        Assert.True(harness.Session.TryEnable(ListenHost, 48733, takeover: false, presentedToken: null, out var enableError), enableError);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Reads_PastGrace_DoNotReleaseUntilTheSweepRuns()
    {
        // Arrange — owner was ready, then its tunnel dropped.
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim(); // start grace
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));

        // Act / Assert — reads never mutate: still Enabled, gate still 503s (never direct).
        Assert.False(harness.Session.ExitReady);
        Assert.True(harness.Session.Enabled);
        Assert.True(harness.Session.RequiresExit);
        Assert.Null(harness.Session.Status(includeToken: false).ReleaseReason);

        // After the one release point every reader agrees, whichever it reads first.
        harness.Session.SweepStaleClaim();
        Assert.False(harness.Session.ExitReady);
        Assert.False(harness.Session.Enabled);
        Assert.False(harness.Session.RequiresExit);
        var status = harness.Session.Status(includeToken: true);
        Assert.False(status.Enabled);
        Assert.False(status.ExitReady);
        Assert.Null(status.ListenHost);
        Assert.Null(status.ListenPort);
        Assert.Null(status.TunnelToken);
        Assert.True(status.HasProfile);

        // The dead owner's old token can no longer mark the exit ready.
        Assert.True(harness.Hub.TryRegister("owner-a", out _));
        Assert.False(harness.Session.TryMarkExitReady(true, token, "owner-a", out var readyError));
        Assert.Equal("vpn is off", readyError);
        Assert.False(harness.Session.ExitReady);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void MutatingEntryPoint_PastGrace_ReleasesBeforeDeciding()
    {
        // Arrange — the sweep timer has not run since grace expired.
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));

        // Act — a second Client enables without takeover or token
        var enabled = harness.Session.TryEnable(ListenHost, 48733, takeover: false, presentedToken: null, out var error);

        // Assert
        Assert.True(enabled, error);
        Assert.Null(harness.Session.Status(includeToken: false).ReleaseReason);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-02")]
    public void Sweep_WhenNoOwnerWasEverSeen_NeverReleasesTheClaim()
    {
        // Arrange — enabled but the owner never marked ready (still coming up, or stuck after reinstall)
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(OneHour);
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: false);

        // Assert — only takeover or an explicit disable ends it
        Assert.True(status.Enabled);
        Assert.Null(status.ReleaseReason);
        Assert.Empty(harness.Logger.Warnings);
        Assert.False(harness.Session.TryEnable(ListenHost, 48733, takeover: false, presentedToken: null, out var error));
        Assert.Equal(VpnSession.ExitInUseError, error);
        Assert.True(harness.Session.TryEnable(ListenHost, 48733, takeover: true, presentedToken: null, out _));
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Status_WhenOwnerReconnectsWithinGrace_KeepsClaim()
    {
        // Arrange
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(TimeSpan.FromSeconds(10));

        // Act — blip recovery
        Assert.True(harness.Hub.TryRegister("owner-a", out _));
        Assert.True(harness.Session.TryMarkExitReady(true, token, "owner-a", out _));
        harness.Time.Advance(VpnSession.OwnerGoneGrace);
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: true);

        // Assert
        Assert.True(status.Enabled);
        Assert.True(status.ExitReady);
        Assert.Equal(token, status.TunnelToken);
        Assert.Null(status.ReleaseReason);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void RequiresExit_WhenSeenOwnerReleasedPastGrace_UnblocksOnlyClientsThatHaveVpnOff()
    {
        // Arrange
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        Assert.True(harness.Session.RequiresExit);
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.False(harness.Session.RequiresExit);
        Assert.False(VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, "viewer", clientWantsVpn: false));
        Assert.True(VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, "viewer"));
    }

    [Fact]
    [Trait("Protocol", "SRV-FC-01")]
    [Trait("Protocol", "SRV-GR-02")]
    public void RequiresExit_WhenClaimNeverHadAnOwner_StaysBlockedIndefinitely()
    {
        // Arrange
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(OneHour);
        harness.Session.SweepStaleClaim();

        // Assert — the gate keeps answering 503 rather than letting playback go direct
        Assert.True(harness.Session.RequiresExit);
        Assert.True(VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, "viewer"));
    }

    [Theory]
    [Trait("Protocol", "SRV-OFF-01")]
    [Trait("Protocol", "SRV-FC-01")]
    [InlineData("0", false)]
    [InlineData(" 0 ", false)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    public void Gate_WithAClaimButNoLiveExit_FailsClosedOnlyForClientsThatWantVpn(string? header, bool blocked)
    {
        // Arrange — a claim with no live exit (the TV turned VPN off before releasing it)
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
        var wantsVpn = VpnPlaybackGate.ClientWantsVpn(header);

        // Act
        var blocks = VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, "viewer", wantsVpn);
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, "viewer", wantsVpn);

        // Assert — a VPN-off client is served directly; everyone else still gets the 503
        Assert.Equal(blocked, blocks);
        Assert.Equal(blocked, decision.Offline);
        Assert.Null(decision.Proxy);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-02")]
    public void Restart_PersistedClaim_StaysEnabledAfterOneHourWithNoOwner()
    {
        // Arrange — the TV was the live exit, then LocalService (or the PC) restarted.
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out _);
        harness.Restart();
        harness.Session.SweepStaleClaim(); // first sweep after restart

        // Act — far past any blip grace
        harness.Time.Advance(OneHour);
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: true);

        // Assert — claim kept and still gating playback, so the owner can mark ready again with its token
        Assert.True(status.Enabled);
        Assert.True(harness.Session.RequiresExit);
        Assert.False(status.ExitReady);
        Assert.Equal(token, status.TunnelToken);
        Assert.Null(status.ReleaseReason);
        Assert.Empty(harness.Logger.Warnings);
        Assert.True(harness.Hub.TryRegister("owner-a", out _));
        Assert.True(harness.Session.TryMarkExitReady(true, token, "owner-a", out var readyError), readyError);
        Assert.True(harness.Session.ExitReady);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-02")]
    public void Restart_LongIdleBeforeTheFirstRead_StillHoldsTheClaim()
    {
        // Arrange — restart, then nothing reads the session for a long time.
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out _);
        harness.Restart();
        harness.Time.Advance(OneHour);

        // Act — first read and sweep after the idle period
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.True(harness.Session.Enabled);
        Assert.True(harness.Session.RequiresExit);
        Assert.Empty(harness.Logger.Warnings);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Restart_OwnerReturnsThenDrops_ReleasesAfterTheShortGrace()
    {
        // Arrange — after the restart the owner came back (seen for this claim), then dropped.
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out _);
        harness.Restart();
        Assert.True(harness.Hub.TryRegister("owner-b", out var tunnel));
        Assert.True(harness.Session.TryMarkExitReady(true, token, "owner-b", out _));
        harness.Hub.Abandon("owner-b", tunnel!);
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.False(harness.Session.Enabled);
        var warning = Assert.Single(harness.Logger.Warnings);
        Assert.Contains("VPN claim by Blue Heron released by LocalService", warning);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Takeover_AfterAnOwnerWasSeen_NewClaimDoesNotInheritTheGrace()
    {
        // Arrange — owner A was seen, then device B takes over and has not marked ready yet.
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out _);
        Assert.True(harness.Session.TryEnable(ListenHost, 48740, takeover: true, presentedToken: null, out _));

        // Act
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.True(harness.Session.Enabled);
        Assert.True(harness.Session.RequiresExit);
        Assert.Null(harness.Session.Status(includeToken: false).ReleaseReason);
        Assert.Empty(harness.Logger.Warnings);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-02")]
    public void Rotation_AfterAnOwnerWasSeen_StartsAClaimWithNoOwnerSeen()
    {
        // Arrange — the token holder rotates its listen port after being the live exit.
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out _);
        Assert.True(harness.Session.TryEnable(ListenHost, 48741, takeover: false, presentedToken: token, out _));

        // Act
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(OneHour);
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.True(harness.Session.Enabled);
        Assert.Empty(harness.Logger.Warnings);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-03")]
    public void Release_IsClearedByTheNextEnable()
    {
        // Arrange
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();
        Assert.Equal(VpnReleaseReasons.OwnerGone, harness.Session.Status(includeToken: false).ReleaseReason);

        // Act
        Assert.True(harness.Session.TryEnable(ListenHost, 48733, takeover: false, presentedToken: null, out _));
        var status = harness.Session.Status(includeToken: false);

        // Assert
        Assert.True(status.Enabled);
        Assert.Null(status.ReleaseReason);
        Assert.Null(status.ReleasedAtUtc);
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-03")]
    public void UserDisable_DoesNotLookLikeAServiceRelease()
    {
        // Arrange
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out _);

        // Act
        Assert.True(harness.Session.TryDisable(takeover: false, token, out var error), error);
        var status = harness.Session.Status(includeToken: false);

        // Assert
        Assert.False(status.Enabled);
        Assert.Null(status.ReleaseReason);
        Assert.Null(status.ReleasedAtUtc);
    }

    [Fact]
    public void Sweep_WhenTheReleaseSaveFails_KeepsTheClaimLogsOnceAndRetries()
    {
        // Arrange — a seen owner is gone past grace, and the disk refuses the write.
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Protector.FailProtect = true;

        // Act — must not throw from the sweep or any reader
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(TimeSpan.FromSeconds(5));
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: false);

        // Assert — claim kept and still gating playback; one error logged, not one per sweep
        Assert.True(status.Enabled);
        Assert.Null(status.ReleaseReason);
        Assert.True(harness.Session.RequiresExit);
        Assert.False(harness.Session.ExitReady);
        Assert.Single(harness.Logger.Errors);
        Assert.DoesNotContain("PrivateKey", harness.Logger.Errors[0], StringComparison.Ordinal);

        // Act — the disk recovers; the next sweep retries and releases
        harness.Protector.FailProtect = false;
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.False(harness.Session.Enabled);
        Assert.Equal(VpnReleaseReasons.OwnerGone, harness.Session.Status(includeToken: false).ReleaseReason);
    }

    [Fact]
    public void Sweep_WhenTheReleaseSaveKeepsFailing_LogsAgainAfterTheInterval()
    {
        // Arrange
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Protector.FailProtect = true;
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(VpnSession.SaveFailureLogInterval + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.Equal(2, harness.Logger.Errors.Count);
        Assert.True(harness.Session.Enabled);
    }

    [Fact]
    public void Sweep_WhenNoOwnerHasBeenSeen_DoesNotReadTheStore()
    {
        // Arrange — a fresh enable has no owner seen; the timer must not unseal the profile.
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
        harness.Protector.ResetCounts();

        // Act
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(OneHour);
        harness.Session.SweepStaleClaim();

        // Assert — no Protect/Unprotect; 5s sweeper interval still sits inside the 30s grace
        Assert.Equal(0, harness.Protector.ProtectCalls);
        Assert.Equal(0, harness.Protector.UnprotectCalls);
        Assert.True(harness.Session.Enabled);
        Assert.Equal(TimeSpan.FromSeconds(5), VpnClaimSweeper.Interval);
        Assert.True(VpnClaimSweeper.Interval < VpnSession.OwnerGoneGrace);
    }

    [Fact]
    public void Sweep_WhenSeenOwnerIsLive_StillReadsTheStore()
    {
        // Arrange — a live owner is the case the timer must still inspect
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out _);
        harness.Protector.ResetCounts();

        // Act
        harness.Session.SweepStaleClaim();

        // Assert — one unseal, no write
        Assert.Equal(0, harness.Protector.ProtectCalls);
        Assert.Equal(1, harness.Protector.UnprotectCalls);
        Assert.True(harness.Session.ExitReady);
    }

    [Fact]
    public void Sweep_LogsWhenTheGraceClockStartsTheOwnerReturnsAndAnUnseenClaimIsHeld()
    {
        // Arrange / Act — claim with no owner seen
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));

        // Assert — held, logged once when the claim starts (a timer sweep does not log again)
        Assert.Single(harness.Logger.Infos, m => m.Contains("holding it with no time limit"));
        harness.Session.SweepStaleClaim();
        harness.Session.SweepStaleClaim();
        Assert.Single(harness.Logger.Infos, m => m.Contains("holding it with no time limit"));

        // Arrange / Act — owner seen, lost, returns
        var token = harness.Session.Status(includeToken: true).TunnelToken;
        Assert.True(harness.Hub.TryRegister("owner-a", out var tunnel));
        Assert.True(harness.Session.TryMarkExitReady(true, token, "owner-a", out _));
        harness.Hub.Abandon("owner-a", tunnel!);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(TimeSpan.FromSeconds(8));
        Assert.True(harness.Hub.TryRegister("owner-a", out _));
        Assert.True(harness.Session.TryMarkExitReady(true, token, "owner-a", out _));

        // Assert
        Assert.Single(harness.Logger.Infos, m => m.Contains("owner tunnel lost; releasing in 30s"));
        Assert.Single(harness.Logger.Infos, m => m.Contains("owner tunnel back after 8s"));
        Assert.All(harness.Logger.Infos, m => Assert.DoesNotContain(token!, m, StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Protocol", "SRV-GR-01")]
    public void Sweep_WhenTheWallClockIsSteppedForward_DoesNotReleaseWithinTheMonotonicGrace()
    {
        // Arrange — owner lost; NTP then steps the wall clock an hour ahead after a reboot.
        using var harness = new Harness();
        MakeLiveExit(harness, "owner-a", out var tunnel);
        harness.Hub.Abandon("owner-a", tunnel);
        harness.Session.SweepStaleClaim();
        harness.Time.Advance(TimeSpan.FromSeconds(5));

        // Act
        harness.Time.StepWallClock(OneHour);
        harness.Session.SweepStaleClaim();

        // Assert
        Assert.True(harness.Session.Enabled);
        Assert.Empty(harness.Logger.Warnings);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-03")]
    public void Enable_WhenOwnerKeepsKey_IsEchoedOnStatusAndClearedOnDisable()
    {
        // Arrange
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));

        // Act
        Assert.True(harness.Session.TryEnable(
            ListenHost, 48732, takeover: false, presentedToken: null, out var error, ownerKeepsKey: true), error);
        var on = harness.Session.Status(includeToken: false);

        // Assert
        Assert.True(on.Enabled);
        Assert.True(on.OwnerKeepsKey);

        // Act — a body that omits the flag (default false) still enables, and
        // takeover from a non-holder clears it.
        Assert.True(harness.Session.TryEnable(
            ListenHost, 48733, takeover: true, presentedToken: null, out _));
        var taken = harness.Session.Status(includeToken: false);
        Assert.True(taken.Enabled);
        Assert.False(taken.OwnerKeepsKey);

        Assert.True(harness.Session.TryDisable(takeover: true, presentedToken: null, out _));
        var off = harness.Session.Status(includeToken: false);
        Assert.False(off.Enabled);
        Assert.False(off.OwnerKeepsKey);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-03")]
    public void Enable_WhenExitCertSha256_IsEchoedOnStatusAndClearedOnDisable()
    {
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        const string pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        Assert.True(harness.Session.TryEnable(
            ListenHost, 48732, takeover: false, presentedToken: null, out var error, exitCertSha256: pin), error);
        var on = harness.Session.Status(includeToken: false);
        Assert.True(on.Enabled);
        Assert.Equal(pin, on.ExitCertSha256);
        Assert.Null(on.TunnelToken);

        var secret = harness.Session.Status(includeToken: true).TunnelToken;
        Assert.False(string.IsNullOrWhiteSpace(secret));

        Assert.True(harness.Session.TryDisable(takeover: true, presentedToken: null, out _));
        var off = harness.Session.Status(includeToken: true);
        Assert.False(off.Enabled);
        Assert.Null(off.ExitCertSha256);
        Assert.Null(off.TunnelToken);
    }

    [Theory]
    [Trait("Protocol", "SRV-MSG-02")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zz23456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef00")]
    public void Enable_WhenExitCertSha256IsMalformed_IsRefusedAndStoresNothing(string pin)
    {
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));

        var ok = harness.Session.TryEnable(
            ListenHost, 48732, takeover: false, presentedToken: null, out var error, exitCertSha256: pin);

        Assert.False(ok);
        Assert.Equal("exitCertSha256 must be 64 hex characters", error);
        Assert.False(harness.Session.Status(includeToken: false).Enabled);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-02")]
    public void Enable_WhenExitCertSha256IsUppercase_IsStoredLowercase()
    {
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        const string upper = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

        Assert.True(harness.Session.TryEnable(
            ListenHost, 48732, takeover: false, presentedToken: null, out var error, exitCertSha256: upper), error);

        Assert.Equal(upper.ToLowerInvariant(), harness.Session.Status(includeToken: false).ExitCertSha256);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-02")]
    public void Enable_WhenRotatedWithoutAPin_ClearsTheStalePin()
    {
        using var harness = new Harness();
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        const string pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        Assert.True(harness.Session.TryEnable(
            ListenHost, 48732, takeover: false, presentedToken: null, out var error, exitCertSha256: pin), error);
        var token = harness.Session.Status(includeToken: true).TunnelToken;

        Assert.True(harness.Session.TryEnable(
            ListenHost, 48733, takeover: false, presentedToken: token, out error), error);

        var after = harness.Session.Status(includeToken: false);
        Assert.True(after.Enabled);
        Assert.Null(after.ExitCertSha256);
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-03")]
    public void Takeover_OfALiveFocusedKeyHolder_IsRefused_ForEnableImportDisableAndDelete()
    {
        // Arrange — race: a second client judged the claim stale, the TV came back before its
        // takeover arrived. The first holder keeps the key; nobody may take it over.
        using var harness = new Harness();
        var token = MakeLiveKeyHolder(harness, "tv-a");

        // Act / Assert
        Assert.False(harness.Session.TryEnable(ListenHost, 48799, takeover: true, presentedToken: null, out var enableError));
        Assert.Equal(VpnSession.ExitInUseError, enableError);
        Assert.False(harness.Session.TryImport(SampleConf(3), takeover: true, out var importError));
        Assert.Equal(VpnSession.ExitInUseError, importError);
        Assert.False(harness.Session.TryDisable(takeover: true, presentedToken: null, out var disableError));
        Assert.Equal(VpnSession.ExitInUseError, disableError);
        Assert.False(harness.Session.TryDelete(takeover: true, presentedToken: null, out var deleteError));
        Assert.Equal(VpnSession.ExitInUseError, deleteError);
        var status = harness.Session.Status(includeToken: true);
        Assert.True(status.ExitReady);
        Assert.True(status.OwnerKeepsKey);
        Assert.Equal(token, status.TunnelToken);
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-03")]
    public void ALiveFocusedKeyHolder_EndsItsOwnClaimWithItsToken()
    {
        // Arrange
        using var harness = new Harness();
        var token = MakeLiveKeyHolder(harness, "tv-a");

        // Act
        var released = harness.Session.TryDisable(takeover: false, presentedToken: token, out var error);

        // Assert
        Assert.True(released, error);
        Assert.False(harness.Session.Enabled);
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-04")]
    public void AKeyHolderWhoseTunnelIsGone_CanBeTakenOver_SoADeadTvNeverStrandsTheKey()
    {
        // Arrange — the TV crashed: its carrier is gone, so it is no longer a live holder.
        using var harness = new Harness();
        MakeLiveKeyHolder(harness, "tv-a", out var tunnel);
        harness.Hub.Abandon("tv-a", tunnel);

        // Act
        var took = harness.Session.TryEnable(ListenHost, 48799, takeover: true, presentedToken: null, out var error);

        // Assert
        Assert.True(took, error);
        Assert.False(harness.Session.Status(includeToken: false).OwnerKeepsKey);
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-02")]
    public void ALiveExitThatDoesNotKeepTheKey_CanStillBeTakenOver()
    {
        // Arrange — a Windows exit (not a focused key holder).
        using var harness = new Harness();
        MakeLiveExit(harness, "pc-a", out _);

        // Act
        var took = harness.Session.TryEnable(ListenHost, 48799, takeover: true, presentedToken: null, out var error);

        // Assert
        Assert.True(took, error);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Sweep_AfterAFailedReachabilityCheck_ReleasesOnlyAnOwnerWhoseTunnelIsGone(bool tunnelStillOpen, bool keeps)
    {
        // Arrange — a live exit whose port the service can no longer connect to
        using var harness = new Harness();
        var token = MakeLiveExit(harness, "owner-a", out var tunnel);
        if (!tunnelStillOpen)
            harness.Hub.Abandon("owner-a", tunnel);
        Assert.True(harness.Session.TryMarkExitReady(false, token, "owner-a", out _, new VpnExitEndpoint(ListenHost, 48732)));
        harness.Session.SweepStaleClaim();

        // Act
        harness.Time.Advance(VpnSession.OwnerGoneGrace + TimeSpan.FromSeconds(1));
        harness.Session.SweepStaleClaim();
        var status = harness.Session.Status(includeToken: false);

        // Assert — an open tunnel holds the claim; a gone one is released, but only once it was seen ready and lost
        Assert.False(status.ExitReady);
        Assert.Equal(keeps, status.Enabled);
        Assert.Equal(keeps ? null : VpnReleaseReasons.OwnerGone, status.ReleaseReason);
    }

    private static string? MakeLiveKeyHolder(Harness harness, string connectionId) =>
        MakeLiveKeyHolder(harness, connectionId, out _);

    private static string? MakeLiveKeyHolder(Harness harness, string connectionId, out VpnClientTunnel tunnel)
    {
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _, ownerKeepsKey: true));
        var token = harness.Session.Status(includeToken: true).TunnelToken;
        Assert.True(harness.Hub.TryRegister(connectionId, out var registered));
        tunnel = registered!;
        Assert.True(harness.Session.TryMarkExitReady(true, token, connectionId, out _));
        Assert.True(harness.Session.ExitReady);
        return token;
    }

    private static string? MakeLiveExit(Harness harness, string connectionId, out VpnClientTunnel tunnel)
    {
        Assert.True(harness.Session.TryImport(SampleConf(), takeover: false, out _));
        Assert.True(harness.Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
        var token = harness.Session.Status(includeToken: true).TunnelToken;
        Assert.True(harness.Hub.TryRegister(connectionId, out var registered));
        tunnel = registered!;
        Assert.True(harness.Session.TryMarkExitReady(true, token, connectionId, out _));
        Assert.True(harness.Session.ExitReady);
        return token;
    }

    private static string SampleConf(byte fill = 0)
    {
        var privateKey = Convert.ToBase64String(Enumerable.Repeat(fill, 32).ToArray());
        var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
        return $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {privateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {publicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;
    }

    /// <summary>A manual clock whose monotonic timestamp moves with the wall clock, unless the wall clock is stepped alone.</summary>
    private sealed class ManualTimeProvider : TimeProvider
    {
        private const long Frequency = 1_000;
        private DateTimeOffset _utc = new(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);
        private long _timestamp = 5_000;

        public override DateTimeOffset GetUtcNow() => _utc;

        public override long GetTimestamp() => _timestamp;

        public override long TimestampFrequency => Frequency;

        public void Advance(TimeSpan delta)
        {
            _utc += delta;
            _timestamp += (long)(delta.TotalSeconds * Frequency);
        }

        /// <summary>An NTP-style step: the wall clock jumps, monotonic time does not.</summary>
        public void StepWallClock(TimeSpan delta) => _utc += delta;
    }

    private sealed class CapturingLogger : ILogger<VpnSession>
    {
        public List<string> Infos { get; } = [];

        public List<string> Warnings { get; } = [];

        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            switch (logLevel)
            {
                case LogLevel.Information:
                    Infos.Add(message);
                    break;
                case LogLevel.Warning:
                    Warnings.Add(message);
                    break;
                case LogLevel.Error:
                    Errors.Add(message);
                    break;
            }
        }
    }

    /// <summary>Real sealing, with an off switch for the write path (a full or locked disk) and call counts.</summary>
    private sealed class FlakyProtector(IHostShareProtector inner) : IHostShareProtector
    {
        public bool FailProtect { get; set; }

        public int ProtectCalls { get; private set; }

        public int UnprotectCalls { get; private set; }

        public void ResetCounts()
        {
            ProtectCalls = 0;
            UnprotectCalls = 0;
        }

        public byte[] Protect(byte[] plaintext)
        {
            ProtectCalls++;
            return FailProtect
                ? throw new CryptographicException("simulated seal failure")
                : inner.Protect(plaintext);
        }

        public byte[] Unprotect(byte[] protectedPayload)
        {
            UnprotectCalls++;
            return inner.Unprotect(protectedPayload);
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _directory;
        private readonly VpnProfileStore _store;

        public Harness()
        {
            _directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-stale-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, "vpn-profile.dat");
            Protector = new FlakyProtector(new VpnProfileProtector(new EphemeralVpnKeySeal()));
            _store = new VpnProfileStore(path, Protector, sealToService: false);
            Hub = new VpnTunnelHub();
            Time = new ManualTimeProvider();
            Session = new VpnSession(_store, Hub, Logger, Time);
        }

        public VpnSession Session { get; private set; }

        public VpnTunnelHub Hub { get; private set; }

        public CapturingLogger Logger { get; } = new();

        public FlakyProtector Protector { get; }

        /// <summary>A LocalService restart: same persisted profile, fresh in-memory state.</summary>
        public void Restart()
        {
            Hub = new VpnTunnelHub();
            Session = new VpnSession(_store, Hub, Logger, Time);
        }

        public ManualTimeProvider Time { get; }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
    }
}