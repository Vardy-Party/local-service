using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The decision table of the shared /play and /v2 gate: (does the Client want VPN) x (state of the
/// stored profile). Business rule: when the Client wants VPN, a request is routed through the VPN
/// exit or refused. It is never served direct.
/// </summary>
public sealed class VpnPlaybackGateTests
{
    private const string ListenHost = "192.168.55.20";
    private const string Connection = "tv-client-1";

    public enum ProfileState
    {
        Missing,
        Unreadable,
        Disabled,
        EnabledNotReady,
        EnabledReady
    }

    public static TheoryData<ProfileState> AllStates => new()
    {
        ProfileState.Missing,
        ProfileState.Unreadable,
        ProfileState.Disabled,
        ProfileState.EnabledNotReady,
        ProfileState.EnabledReady
    };

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [MemberData(nameof(AllStates))]
    public void Open_WhenTheClientHasVpnOff_IsAlwaysDirect(ProfileState state)
    {
        // Arrange
        using var harness = new Harness(state);

        // Act
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, Connection, clientWantsVpn: false);
        var blocks = VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, Connection, clientWantsVpn: false);

        // Assert
        Assert.False(decision.Offline);
        Assert.Null(decision.Proxy);
        Assert.Null(decision.Error);
        Assert.False(blocks);
    }

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData(ProfileState.Missing, VpnPlaybackGate.NoProfileError)]
    [InlineData(ProfileState.Unreadable, VpnPlaybackGate.ExitOfflineError)]
    [InlineData(ProfileState.Disabled, VpnPlaybackGate.ExitOfflineError)]
    [InlineData(ProfileState.EnabledNotReady, VpnPlaybackGate.ExitOfflineError)]
    public void Open_WhenTheClientWantsVpn_AndThereIsNoLiveExit_RefusesWithTheTruthfulReason(ProfileState state, string expectedError)
    {
        // Arrange
        using var harness = new Harness(state);

        // Act
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, Connection, clientWantsVpn: true);
        var blocks = VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, Connection, clientWantsVpn: true);

        // Assert
        Assert.True(decision.Offline);
        Assert.Null(decision.Proxy);
        Assert.Equal(expectedError, decision.Error);
        Assert.True(blocks);
    }

    [Fact]
    [Trait("Protocol", "SRV-FC-03")]
    public async Task Open_WhenTheClientWantsVpn_AndTheExitIsReady_HandsOutTheExitProxy()
    {
        // Arrange
        using var harness = new Harness(ProfileState.EnabledReady);

        // Act
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, Connection, clientWantsVpn: true);

        // Assert
        await using var proxy = decision.Proxy;
        Assert.False(decision.Offline);
        Assert.Null(decision.Error);
        Assert.NotNull(proxy);
        Assert.False(VpnPlaybackGate.BlocksPlayback(harness.Session, harness.Hub, Connection, clientWantsVpn: true));
    }

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData(null)]
    [InlineData("")]
    public void Open_WhenTheClientWantsVpn_AndTheRequestNamesNoConnection_NeverGoesDirect(string? connectionId)
    {
        // Arrange
        using var harness = new Harness(ProfileState.EnabledReady);

        // Act
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, connectionId, clientWantsVpn: true);

        // Assert
        Assert.True(decision.Offline);
        Assert.Null(decision.Proxy);
        Assert.Equal(VpnPlaybackGate.ExitOfflineError, decision.Error);
    }

    /// <summary>The business rule itself, over every profile state and every spelling of the header.</summary>
    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [MemberData(nameof(AllStates))]
    public async Task WhenTheClientWantsVpn_NoProfileStateEverYieldsADirectDecision(ProfileState state)
    {
        // Arrange
        using var harness = new Harness(state);
        string?[] headers = [null, "", "1", "true", "yes", " 1 "];

        // Act
        var decisions = headers
            .Select(h => VpnPlaybackGate.Open(harness.Session, harness.Hub, Connection, VpnPlaybackGate.ClientWantsVpn(h)))
            .ToArray();

        // Assert: refused, or routed through a proxy; never "offline: false with no proxy".
        try
        {
            Assert.All(decisions, d => Assert.True(d.Offline || d.Proxy is not null));
        }
        finally
        {
            foreach (var d in decisions)
            {
                if (d.Proxy is not null)
                {
                    await d.Proxy.DisposeAsync();
                }
            }
        }
    }

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData(ProfileState.Missing, VpnExitState.Missing)]
    [InlineData(ProfileState.Unreadable, VpnExitState.Unreadable)]
    [InlineData(ProfileState.Disabled, VpnExitState.Disabled)]
    [InlineData(ProfileState.EnabledNotReady, VpnExitState.EnabledNotReady)]
    [InlineData(ProfileState.EnabledReady, VpnExitState.Ready)]
    public void ExitState_NamesTheStoredProfileState(ProfileState state, VpnExitState expected)
    {
        // Arrange
        using var harness = new Harness(state);

        // Act
        var actual = harness.Session.ExitState();

        // Assert
        Assert.Equal(expected, actual);
    }

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData(ProfileState.Unreadable)]
    [InlineData(ProfileState.Disabled)]
    [InlineData(ProfileState.EnabledNotReady)]
    [InlineData(ProfileState.EnabledReady)]
    public async Task Open_UnsealsTheStoredProfileOnce(ProfileState state)
    {
        // Arrange
        using var harness = new Harness(state);
        var before = harness.Unseals;

        // Act
        var decision = VpnPlaybackGate.Open(harness.Session, harness.Hub, Connection, clientWantsVpn: true);

        // Assert: one snapshot decides the route, so a profile written mid-request cannot give a mixed answer.
        Assert.Equal(1, harness.Unseals - before);
        if (decision.Proxy is not null)
        {
            await decision.Proxy.DisposeAsync();
        }
    }

    [Theory]
    [Trait("Protocol", "SRV-FC-03")]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData(" 0 ", false)]
    public void ClientWantsVpn_IsFalseOnlyForAnExplicitZero(string? header, bool expected)
    {
        // Arrange / Act
        var wants = VpnPlaybackGate.ClientWantsVpn(header);

        // Assert
        Assert.Equal(expected, wants);
    }

    [Fact]
    public void AProfileThatCannotBeOpened_IsUnreadableAndKeepsRequestsOffTheHostsOwnNetwork()
    {
        // Arrange — a directory where the file belongs: it cannot be opened, and File.Exists says it is not there
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-gate-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        Directory.CreateDirectory(path);
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);
        var session = new VpnSession(store, new VpnTunnelHub(), NullLogger<VpnSession>.Instance);

        try
        {
            // Act
            var state = session.ExitState();
            var requiresExit = session.RequiresExit;

            // Assert
            Assert.Equal(VpnExitState.Unreadable, state);
            Assert.True(requiresExit);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _directory;
        private readonly CountingProtector _protector;

        public Harness(ProfileState state)
        {
            _directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-gate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, "vpn-profile.dat");
            _protector = new CountingProtector(new VpnProfileProtector(new EphemeralVpnKeySeal()));
            var store = new VpnProfileStore(path, _protector, sealToService: false);
            Hub = new VpnTunnelHub();
            Session = new VpnSession(store, Hub, NullLogger<VpnSession>.Instance);

            switch (state)
            {
                case ProfileState.Missing:
                    break;
                case ProfileState.Unreadable:
                    File.WriteAllBytes(path, [1, 2, 3, 4]);
                    break;
                case ProfileState.Disabled:
                    Assert.True(Session.TryImport(SampleConf(), takeover: false, out _));
                    break;
                case ProfileState.EnabledNotReady:
                    Assert.True(Session.TryImport(SampleConf(), takeover: false, out _));
                    Assert.True(Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
                    break;
                case ProfileState.EnabledReady:
                    Assert.True(Session.TryImport(SampleConf(), takeover: false, out _));
                    Assert.True(Session.TryEnable(ListenHost, 48732, takeover: false, presentedToken: null, out _));
                    var token = Session.Status(includeToken: true).TunnelToken;
                    Assert.True(Hub.TryRegister(Connection, out _));
                    Assert.True(Session.TryMarkExitReady(true, token, Connection, out _));
                    break;
            }
        }

        public VpnSession Session { get; }

        /// <summary>How many times the stored profile has been unsealed (one per store read of an existing file).</summary>
        public int Unseals => _protector.Unprotects;

        public VpnTunnelHub Hub { get; }

        public void Dispose()
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }

        private static string SampleConf()
        {
            var privateKey = Convert.ToBase64String(new byte[32]);
            var publicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
            return $"""
                [Interface]
                # Device: Placeholder Device
                PrivateKey = {privateKey}
                Address = 10.64.0.2/32
                DNS = 100.64.0.0

                [Peer]
                PublicKey = {publicKey}
                AllowedIPs = 0.0.0.0/0,::0/0
                Endpoint = 192.0.2.10:51820
                """;
        }
    }

    private sealed class CountingProtector(IHostShareProtector inner) : IHostShareProtector
    {
        private int _unprotects;

        public int Unprotects => Volatile.Read(ref _unprotects);

        public byte[] Protect(byte[] plaintext) => inner.Protect(plaintext);

        public byte[] Unprotect(byte[] protectedPayload)
        {
            Interlocked.Increment(ref _unprotects);
            return inner.Unprotect(protectedPayload);
        }
    }
}
