using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// xUnit 2.9 records a thrown skip as a failure. <see cref="FactAttribute.Skip"/>
/// is how a case shows up as skipped.
/// </summary>
public sealed class NotServiceProcessFactAttribute : FactAttribute
{
    public NotServiceProcessFactAttribute()
    {
        if (VpnProfileAccess.IsServiceProcess())
        {
            Skip = "This process is the local-service account.";
        }
    }
}

public sealed class WindowsServiceFactAttribute : FactAttribute
{
    public WindowsServiceFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "The Windows service DACL is checked on Windows.";
        }
        else if (VpnProfileAccess.IsServiceProcess())
        {
            Skip = "This process is the local-service account, so it can read the sealed file.";
        }
    }
}

public sealed class UnixOwnerFactAttribute : FactAttribute
{
    public UnixOwnerFactAttribute()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Skip = "The Unix owner seal is checked on Linux and macOS.";
        }
        else if (VpnProfileAccess.IsServiceProcess())
        {
            Skip = "This process is the local-service account, so a file it creates is not another uid.";
        }
    }
}

public sealed class WireGuardProfileParserTests
{
    private static readonly string PrivateKey = Convert.ToBase64String(new byte[32]);
    private static readonly string PublicKey = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());

    [Fact]
    public void TryParse_WhenMullvadFile_ExposesDeviceEndpointAndDns()
    {
        // Arrange
        var conf = $"""
            [Interface]
            # Device: Blue Heron
            PrivateKey = {PrivateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {PublicKey}
            AllowedIPs = 0.0.0.0/0,::0/0
            Endpoint = 192.0.2.10:51820
            """;

        // Act
        var parsed = WireGuardProfileParser.TryParse(conf, out var profile, out var error);

        // Assert
        Assert.True(parsed);
        Assert.Null(error);
        Assert.NotNull(profile);
        Assert.Equal("Blue Heron", profile.DeviceName);
        Assert.Equal("192.0.2.10:51820", profile.ServerLabel);
        Assert.Equal("100.64.0.0", profile.Dns);
        Assert.DoesNotContain("PrivateKey", profile.Describe(), StringComparison.Ordinal);
        Assert.DoesNotContain(PrivateKey, profile.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void TryParse_WhenPrivateKeyMissing_Rejects()
    {
        // Arrange
        var conf = $"""
            [Interface]
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {PublicKey}
            Endpoint = 192.0.2.10:51820
            """;

        // Act
        var parsed = WireGuardProfileParser.TryParse(conf, out var profile, out var error);

        // Assert
        Assert.False(parsed);
        Assert.Null(profile);
        Assert.Equal("WireGuard profile is missing Interface PrivateKey", error);
    }

    [Fact]
    public void TryParse_WhenEndpointMissing_RejectsWithEndpointReason()
    {
        // Arrange
        var conf = $"""
            [Interface]
            PrivateKey = {PrivateKey}
            Address = 10.64.0.2/32
            DNS = 100.64.0.0

            [Peer]
            PublicKey = {PublicKey}
            """;

        // Act
        var parsed = WireGuardProfileParser.TryParse(conf, out var profile, out var error);

        // Assert
        Assert.False(parsed);
        Assert.Null(profile);
        Assert.Equal("WireGuard profile is missing Peer Endpoint", error);
    }

    [Theory]
    [InlineData("gb-lon-wg-001.mullvad.net:51820", true)]
    [InlineData("mullvad.net:51820", true)]
    [InlineData("mullvad.net.evil.example:51820", false)]
    [InlineData("evil-mullvad.net.example:51820", false)]
    [InlineData("192.0.2.10:51820", false)]
    public void IsMullvadRelayEndpoint_MatchesSuffixNotSubstring(string endpoint, bool expected)
    {
        // Arrange / Act
        var isMullvad = WireGuardProfile.IsMullvadRelayEndpoint(endpoint);

        // Assert
        Assert.Equal(expected, isMullvad);
    }
}

public sealed class LanAddressTests
{
    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.5.5", true)]
    [InlineData("172.31.255.255", true)]
    [InlineData("192.168.55.20", true)]
    [InlineData("169.254.10.10", true)]
    [InlineData("fd00::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("ff02::1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("192.0.2.20", false)]
    [InlineData("172.32.0.1", false)]
    [InlineData("255.255.255.255", false)]
    public void IsPrivateOrLinkLocal_AcceptsOnlyLanRanges(string text, bool accepted)
    {
        // Arrange
        // Act
        var result = LanAddress.IsPrivateOrLinkLocal(text);

        // Assert
        Assert.Equal(accepted, result);
    }
}

public sealed class VpnProfileStoreTests
{
    [Fact]
    public void Save_WritesCiphertextWithoutTheConf()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-seal-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);
        var privateKey = Convert.ToBase64String(new byte[32]);
        var profile = SampleProfile(privateKey);

        try
        {
            // Act
            store.Save(profile);
            var onDisk = File.ReadAllBytes(path);
            var loaded = store.Read();

            // Assert
            Assert.DoesNotContain(privateKey, Encoding.UTF8.GetString(onDisk), StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateKey", Encoding.UTF8.GetString(onDisk), StringComparison.Ordinal);
            Assert.Equal((byte)'V', onDisk[0]);
            Assert.False(loaded.Unreadable);
            Assert.Equal(profile.Conf, loaded.Profile?.Conf);
            Assert.Equal("Blue Heron", loaded.Profile?.DeviceName);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Read_WhenFileMissing_IsAbsent()
    {
        // Arrange
        var path = Path.Combine(Path.GetTempPath(), "vardy-vpn-missing-" + Guid.NewGuid().ToString("N"), "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);

        // Act
        var loaded = store.Read();

        // Assert
        Assert.True(loaded.Absent);
        Assert.False(loaded.Unreadable);
        Assert.Null(loaded.Profile);
    }

    [Fact]
    public void Read_WhenSomethingThatCannotBeReadIsAtThePath_IsUnreadableNotAbsent()
    {
        // Arrange — a directory where the file belongs is refused on every platform
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-denied-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        Directory.CreateDirectory(path);
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);

        try
        {
            // Act
            var loaded = store.Read();

            // Assert
            Assert.True(loaded.Unreadable);
            Assert.False(loaded.Absent);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [LinuxFact]
    public void Read_WhenTheDirectoryMayNotBeSearched_IsUnreadableNotAbsent()
    {
        if (!OperatingSystem.IsLinux() || VpnProfileAccess.CurrentEuid() == 0)
        {
            return; // root ignores directory modes
        }

        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-locked-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);

        try
        {
            store.Save(SampleProfile(Convert.ToBase64String(new byte[32])));
            File.SetUnixFileMode(directory, UnixFileMode.None);

            // Act
            var loaded = store.Read();

            // Assert
            Assert.True(loaded.Unreadable);
            Assert.False(loaded.Absent);
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Read_WhenSealedWithAnotherKey_IsUnreadable()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-other-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        var written = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);
        var reader = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);

        try
        {
            written.Save(SampleProfile(Convert.ToBase64String(new byte[32])));

            // Act
            var loaded = reader.Read();

            // Assert
            Assert.True(loaded.Unreadable);
            Assert.False(loaded.Absent);
            Assert.Null(loaded.Profile);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void Read_WhenPayloadTruncated_IsSealedButUnreadable()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-trunc-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: false);

        try
        {
            store.Save(SampleProfile(Convert.ToBase64String(new byte[32])));
            File.WriteAllBytes(path, "VP"u8.ToArray());

            // Act
            var loaded = store.Read();

            // Assert
            Assert.True(loaded.Unreadable);
            Assert.Null(loaded.Profile);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [NotServiceProcessFact]
    public void Save_WhenNotTheServiceAccount_Refuses()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-refuse-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: true);

        try
        {
            // Act
            var error = Assert.Throws<VpnProfileNotPermittedException>(() => store.Save(SampleProfile(Convert.ToBase64String(new byte[32]))));

            // Assert
            Assert.Contains("local-service account", error.Message, StringComparison.Ordinal);
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [WindowsServiceFact]
    [SupportedOSPlatform("windows")]
    public void GrantServiceAccountOnly_HidesTheFileFromTheInteractiveUser()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-acl-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "vpn-profile.dat");
        File.WriteAllBytes(path, "VPNG"u8.ToArray());
        var service = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);

        try
        {
            // Act
            VpnProfileAccess.GrantWindows(path, service);

            // Assert
            Assert.True(VpnProfileAccess.IsServiceAccountOnly(path));
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(path));
        }
        finally
        {
            VpnProfileAccess.GrantCurrentProcess(path);
            DeleteDirectory(directory);
        }
    }

    [Theory]
    [InlineData(150u, 501u, false)]
    [InlineData(0u, 0u, false)]
    [InlineData(150u, 150u, true)]
    public void UnixModeAndOwnerSealed_RequiresTheServiceUid(uint serviceUid, uint ownerUid, bool accepted)
    {
        // Arrange
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        // Act
        var sealedToService = VpnProfileAccess.UnixModeAndOwnerSealed(ownerUid, serviceUid, mode, isDirectory: false);

        // Assert
        Assert.Equal(accepted, sealedToService);
    }

    [Fact]
    public void UnixModeAndOwnerSealed_WhenGroupCanRead_Rejects()
    {
        // Arrange
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;

        // Act
        var sealedToService = VpnProfileAccess.UnixModeAndOwnerSealed(150, 150, mode, isDirectory: false);

        // Assert
        Assert.False(sealedToService);
    }

    [Fact]
    public void TryAcceptLookedUpAccount_RejectsAMissingAccountAndRoot()
    {
        // Arrange
        // Act
        var missing = VpnProfileAccess.TryAcceptLookedUpAccount(false, 0, 0, out _, out _);
        var root = VpnProfileAccess.TryAcceptLookedUpAccount(true, 0, 0, out _, out _);
        var accepted = VpnProfileAccess.TryAcceptLookedUpAccount(true, 450, 450, out var uid, out var gid);

        // Assert
        Assert.False(missing);
        Assert.False(root);
        Assert.True(accepted);
        Assert.Equal(450u, uid);
        Assert.Equal(450u, gid);
    }

    [UnixOwnerFact]
    public void Getpwnam_FindsRootAndAMissingNameDoesNotResolve()
    {
        // Arrange
        // Act
        var foundRoot = VpnProfileAccess.TryLookupAccount("root", out var uid, out _);
        var accepted = VpnProfileAccess.TryAcceptLookedUpAccount(foundRoot, uid, 0, out _, out _);
        var missing = VpnProfileAccess.TryLookupAccount("vardyparty-no-such-account", out _, out _);

        // Assert
        Assert.True(foundRoot);
        Assert.Equal(0u, uid);
        Assert.False(accepted);
        Assert.False(missing);
    }

    [UnixOwnerFact]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public void IsServiceAccountOnly_WhenFileIsOwnedByThisProcess_RejectsUnlessItIsTheServiceAccount()
    {
        // Arrange
        var directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "vpn-profile.dat");
        File.WriteAllBytes(path, "VPNG"u8.ToArray());
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        try
        {
            // Act
            var ownerKnown = VpnProfileAccess.TryReadOwnerUid(path, out var owner);
            var serviceOnly = VpnProfileAccess.IsServiceAccountOnly(path);

            // Assert
            Assert.True(ownerKnown);
            Assert.Equal(VpnProfileAccess.CurrentEuid(), owner);
            Assert.False(serviceOnly);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static VpnStoredProfile SampleProfile(string privateKey)
    {
        return new VpnStoredProfile(
            Conf: "PrivateKey = " + privateKey,
            DeviceName: "Blue Heron",
            ServerLabel: "192.0.2.10:51820",
            Dns: "100.64.0.0",
            Enabled: false,
            ListenHost: null,
            ListenPort: null,
            TunnelToken: null);
    }

    private static void DeleteDirectory(string directory)
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

public sealed class VpnTunnelHubTests
{
    [Fact]
    [Trait("Protocol", "SRV-MSG-05")]
    public void TryAttach_WhenConnectionIsStillOpen_RejectsTheSecondSocket()
    {
        // Arrange
        var hub = new VpnTunnelHub();
        using var first = new IdleSocket();
        using var second = new IdleSocket();

        // Act
        var attached = hub.TryAttach("viewer-blue-heron", first, out _);
        var rejected = hub.TryAttach("viewer-blue-heron", second, out _);

        // Assert
        Assert.True(attached);
        Assert.False(rejected);
        Assert.True(hub.IsConnected("viewer-blue-heron"));
        Assert.True(hub.HasOpenTunnel());
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-05")]
    public void TryRegister_IsVisibleBeforeTheSocketIsBound()
    {
        // Arrange
        var hub = new VpnTunnelHub();

        // Act
        var registered = hub.TryRegister("viewer-blue-heron", out var tunnel);
        var visible = hub.HasOpenTunnel() && hub.IsConnected("viewer-blue-heron");
        using var socket = new IdleSocket();
        tunnel!.Bind(socket);
        var second = hub.TryRegister("viewer-blue-heron", out _);

        // Assert
        Assert.True(registered);
        Assert.NotNull(tunnel);
        Assert.True(visible);
        Assert.True(hub.HasOpenTunnel());
        Assert.False(second);
    }

    private sealed class IdleSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => WebSocketState.Open;

        public override string? SubProtocol => null;

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override void Dispose()
        {
        }

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromException<WebSocketReceiveResult>(new InvalidOperationException("idle"));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}

public sealed class VpnEndpointTests : IClassFixture<LocalServiceWebApplicationFactory>
{
    private const string ListenHost = "192.168.55.20";
    private readonly LocalServiceWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public VpnEndpointTests(LocalServiceWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
        _client.Timeout = TimeSpan.FromSeconds(15);
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-03")]
    public async Task Profile_RoundTrip_HidesThePrivateKeyAndOmitsTheTunnelToken()
    {
        await ClearProfile();
        try
        {
            // Arrange
            var privateKey = Convert.ToBase64String(new byte[32]);

            // Act
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(privateKey) });
            using var beforeEnable = await _client.GetAsync("/vpn");
            var beforeBody = await beforeEnable.Content.ReadAsStringAsync();
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            var enableBody = await enable.Content.ReadAsStringAsync();
            using var get = await _client.GetAsync("/vpn");
            var body = await get.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal(HttpStatusCode.OK, beforeEnable.StatusCode);
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            using var beforeDoc = JsonDocument.Parse(beforeBody);
            Assert.False(beforeDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(beforeDoc.RootElement.GetProperty("tunnelToken").ValueKind == JsonValueKind.Null);
            using var enableDoc = JsonDocument.Parse(enableBody);
            var token = enableDoc.RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));
            Assert.DoesNotContain(privateKey, enableBody, StringComparison.Ordinal);
            Assert.DoesNotContain(privateKey, beforeBody, StringComparison.Ordinal);
            Assert.DoesNotContain(privateKey, body, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateKey", body, StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("tunnelToken").ValueKind == JsonValueKind.Null);
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("unreadable").GetBoolean());
            Assert.Equal("Blue Heron", doc.RootElement.GetProperty("exitDevice").GetString());
            Assert.Equal("192.0.2.10:51820", doc.RootElement.GetProperty("serverLabel").GetString());
            Assert.Equal(ListenHost, doc.RootElement.GetProperty("listenHost").GetString());
            Assert.False(doc.RootElement.GetProperty("exitReady").GetBoolean());
            // Additive release fields are present and null unless LocalService itself released the claim.
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("releaseReason").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("releasedAtUtc").ValueKind);
            // Additive: omitted by old clients, default false when missing from the body.
            Assert.False(doc.RootElement.GetProperty("ownerKeepsKey").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-03")]
    public async Task Enable_WhenOwnerKeepsKey_IsEchoedOnGetAndClearedOnDisable()
    {
        await ClearProfile();
        try
        {
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            using var enable = await _client.PostAsJsonAsync(
                "/vpn/enable",
                new { listenHost = ListenHost, listenPort = 48732, ownerKeepsKey = true });
            var enableBody = await enable.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            using var enableDoc = JsonDocument.Parse(enableBody);
            Assert.True(enableDoc.RootElement.GetProperty("ownerKeepsKey").GetBoolean());

            using var get = await _client.GetAsync("/vpn");
            using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("ownerKeepsKey").GetBoolean());

            using var disable = await _client.PostAsJsonAsync("/vpn/disable", new { takeover = true });
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.False(afterDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.False(afterDoc.RootElement.GetProperty("ownerKeepsKey").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-03")]
    [Trait("Protocol", "SRV-MSG-03")]
    public async Task Enable_WhenExitCertSha256_IsEchoedOnGetAndGetOmitsTheTunnelToken()
    {
        await ClearProfile();
        try
        {
            const string pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            using var enable = await _client.PostAsJsonAsync(
                "/vpn/enable",
                new { listenHost = ListenHost, listenPort = 48732, exitCertSha256 = pin });
            var enableBody = await enable.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            using var enableDoc = JsonDocument.Parse(enableBody);
            Assert.False(string.IsNullOrWhiteSpace(enableDoc.RootElement.GetProperty("tunnelToken").GetString()));
            Assert.Equal(pin, enableDoc.RootElement.GetProperty("exitCertSha256").GetString());

            using var get = await _client.GetAsync("/vpn");
            var getBody = await get.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(getBody);
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal(pin, doc.RootElement.GetProperty("exitCertSha256").GetString());
            Assert.True(doc.RootElement.GetProperty("tunnelToken").ValueKind == JsonValueKind.Null);
            Assert.DoesNotContain(enableDoc.RootElement.GetProperty("tunnelToken").GetString()!, getBody, StringComparison.Ordinal);

            using var disable = await _client.PostAsJsonAsync("/vpn/disable", new { takeover = true });
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.True(afterDoc.RootElement.GetProperty("exitCertSha256").ValueKind == JsonValueKind.Null);
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-02")]
    public async Task Enable_WhenExitCertSha256IsMalformed_Returns400()
    {
        await ClearProfile();
        try
        {
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            using var enable = await _client.PostAsJsonAsync(
                "/vpn/enable",
                new { listenHost = ListenHost, listenPort = 48732, exitCertSha256 = "not-hex" });

            Assert.Equal(HttpStatusCode.BadRequest, enable.StatusCode);
            using var get = await _client.GetAsync("/vpn");
            using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    public async Task Profile_Get_ReturnsTheStoredConf()
    {
        await ClearProfile();
        try
        {
            // Arrange
            var privateKey = Convert.ToBase64String(new byte[32]);
            var conf = SampleConf(privateKey);
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            // Act
            using var get = await _client.GetAsync("/vpn/profile");

            // Assert
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
            Assert.Equal(conf, doc.RootElement.GetProperty("conf").GetString());
            Assert.Equal("Blue Heron", doc.RootElement.GetProperty("exitDevice").GetString());
            Assert.Equal("192.0.2.10:51820", doc.RootElement.GetProperty("serverLabel").GetString());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    public async Task Profile_Get_WhenNoneStored_Returns404()
    {
        await ClearProfile();

        // Act
        using var get = await _client.GetAsync("/vpn/profile");

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        using var doc = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        Assert.Equal("WireGuard profile is not stored", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact(Timeout = 30000)]
    [Trait("Protocol", "SRV-KEY-05")]
    public async Task Tunnel_ReadyClearsWhenTheOwnerTunnelCloses()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = _factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-blue-heron";
                request.Headers[VpnSession.TunnelTokenHeader] = token;
            };
            var uri = new UriBuilder(_factory.Server.BaseAddress) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            // Act
            using var ready = await PostReady(token);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            Assert.True(JsonDocument.Parse(await ready.Content.ReadAsStringAsync()).RootElement.GetProperty("exitReady").GetBoolean());

            using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
            {
            }

            socket.Dispose();
            socket = null;

            // The server's Abandon may lag the client's close: poll until the
            // readiness clears (bounded, so a real regression still fails).
            JsonElement after = default;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            var readyAgain = true;
            while (DateTimeOffset.UtcNow < deadline && readyAgain)
            {
                using var status = await _client.GetAsync("/vpn");
                using var doc = JsonDocument.Parse(await status.Content.ReadAsStringAsync());
                after = doc.RootElement.Clone();
                readyAgain = after.GetProperty("exitReady").GetBoolean();
                if (readyAgain)
                {
                    await Task.Delay(200);
                }
            }

            // Assert
            Assert.True(after.GetProperty("enabled").GetBoolean());
            Assert.False(readyAgain);
        }
        finally
        {
            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Theory]
    [Trait("Protocol", "SRV-MSG-02")]
    [InlineData("127.0.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("224.0.0.1")]
    [InlineData("ff02::1")]
    [InlineData("8.8.8.8")]
    [InlineData("192.0.2.20")]
    [InlineData("172.32.0.1")]
    [InlineData("255.255.255.255")]
    public async Task Enable_WhenListenHostIsNotLan_Returns400(string listenHost)
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);

            // Act
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost, listenPort = 48732 });
            var body = await enable.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.BadRequest, enable.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("listenHost must be a LAN address", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact(Timeout = 20000)]
    [Trait("Protocol", "SRV-FC-01")]
    public async Task Play_WhenVpnEnabledAndExitOffline_Returns503()
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

            // Act
            using var response = await _client.GetAsync("/play/" + Uri.EscapeDataString("https://streams.example/live"));

            // Assert
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("vpn exit is offline", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact(Timeout = 20000)]
    [Trait("Protocol", "SRV-FC-01")]
    public async Task Mp_WhenVpnEnabledAndExitOffline_Returns503()
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

            // Act
            using var response = await _client.PostAsJsonAsync("/v2", new { pageUrl = "https://streams.example/match" });

            // Assert
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("vpn exit is offline", doc.RootElement.GetProperty("error").GetString());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact(Timeout = 20000)]
    [Trait("Protocol", "SRV-FC-01")]
    public async Task PlayAndMp_WhenProfileIsTruncated_Return503()
    {
        await ClearProfile();
        var store = _factory.Services.GetRequiredService<VpnProfileStore>();
        var directory = Path.GetDirectoryName(store.FilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(store.FilePath, "VP"u8.ToArray());
        try
        {
            // Act
            using var play = await _client.GetAsync("/play/" + Uri.EscapeDataString("https://streams.example/live"));
            using var mp = await _client.PostAsJsonAsync("/v2", new { pageUrl = "https://streams.example/match" });
            using var status = await _client.GetAsync("/vpn");
            var body = await status.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.ServiceUnavailable, play.StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, mp.StatusCode);
            using var playDoc = JsonDocument.Parse(await play.Content.ReadAsStringAsync());
            using var mpDoc = JsonDocument.Parse(await mp.Content.ReadAsStringAsync());
            Assert.Equal("vpn exit is offline", playDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal("vpn exit is offline", mpDoc.RootElement.GetProperty("error").GetString());
            Assert.DoesNotContain("PrivateKey", body, StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("unreadable").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("enabled").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact(Timeout = 30000)]
    [Trait("Protocol", "SRV-SEC-04")]
    [Trait("Protocol", "SRV-KEY-05")]
    public async Task Tunnel_OpensWithAuth0Only_AndExitReadyStaysFalseUntilReadyWithTheToken()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            // Act
            using var readyWithoutTunnel = await PostReady(token);
            using var readyWithoutToken = await PostReady(null);
            using var tunnelWithoutToken = new HttpRequestMessage(HttpMethod.Get, "/vpn/tunnel");
            tunnelWithoutToken.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-blue-heron");
            using var rejected = await _client.SendAsync(tunnelWithoutToken);

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = _factory.Server.CreateWebSocketClient();
            // The carrier websocket is authorised by Auth0; the tunnel token is
            // no longer required on this route so GET /vpn can omit it.
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-blue-heron";
            };
            var uri = new UriBuilder(_factory.Server.BaseAddress) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);
            using var readyWithTunnel = await PostReady(token);

            using var secondCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var second = _factory.Server.CreateWebSocketClient();
            second.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-blue-heron";
                request.Headers[VpnSession.TunnelTokenHeader] = token;
            };
            var duplicate = await Record.ExceptionAsync(() => second.ConnectAsync(uri, secondCts.Token));
            if (duplicate is null)
            {
                throw new InvalidOperationException("A second tunnel was accepted while the first was still open.");
            }

            // Assert
            Assert.Equal(HttpStatusCode.OK, readyWithoutTunnel.StatusCode);
            using var before = JsonDocument.Parse(await readyWithoutTunnel.Content.ReadAsStringAsync());
            Assert.False(before.RootElement.GetProperty("exitReady").GetBoolean());
            Assert.Equal(HttpStatusCode.Unauthorized, readyWithoutToken.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(HttpStatusCode.OK, readyWithTunnel.StatusCode);
            using var after = JsonDocument.Parse(await readyWithTunnel.Content.ReadAsStringAsync());
            Assert.True(after.RootElement.GetProperty("exitReady").GetBoolean());
            Assert.Contains("409", duplicate.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public async Task SelfTest_WhenVpnIsOff_Returns409NamingVpnEnabledHop()
    {
        await ClearProfile();

        // Act
        using var response = await _client.PostAsync("/vpn/self-test", content: null);
        var body = await response.Content.ReadAsStringAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("viaVpn").GetBoolean());
        Assert.Equal(VpnSelfTest.HopVpnEnabled, doc.RootElement.GetProperty("failedHop").GetString());
        Assert.Equal("vpn is off", doc.RootElement.GetProperty("error").GetString());
        AssertHop(doc, VpnSelfTest.HopVpnEnabled, ok: false, "vpn is off");
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public async Task SelfTest_WhenVpnEnabledButTunnelMissing_FailsAtTunnelConnectedHop()
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

            // Act
            using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            request.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-blue-heron");
            using var response = await _client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            // Assert — stop at the first broken hop (tunnel), not a generic "offline".
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(VpnSelfTest.HopTunnelConnected, doc.RootElement.GetProperty("failedHop").GetString());
            Assert.Contains("tunnel websocket", doc.RootElement.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
            AssertHop(doc, VpnSelfTest.HopVpnEnabled, ok: true);
            AssertHop(doc, VpnSelfTest.HopProfileReadable, ok: true);
            AssertHop(doc, VpnSelfTest.HopConfValid, ok: true);
            AssertHop(doc, VpnSelfTest.HopConnectionId, ok: true);
            AssertHop(doc, VpnSelfTest.HopTunnelConnected, ok: false);
            Assert.Equal(5, doc.RootElement.GetProperty("hops").GetArrayLength());
            var confHop = doc.RootElement.GetProperty("hops").EnumerateArray()
                .First(h => h.GetProperty("id").GetString() == VpnSelfTest.HopConfValid);
            Assert.DoesNotContain("PrivateKey", confHop.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact(Timeout = 30000)]
    [Trait("Protocol", "SRV-MSG-04")]
    [Trait("Protocol", "SRV-FC-02")]
    public async Task SelfTest_WhenExitReady_AsksProbeThroughTheVpnProxy()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — replace the real HTTP probe with one that records the proxy URL.
            var fake = new RecordingVpnSelfTestProbe();
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(fake);
                });
            });
            var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-self-test";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            Assert.True(JsonDocument.Parse(await ready.Content.ReadAsStringAsync()).RootElement.GetProperty("exitReady").GetBoolean());

            // Act
            using var selfTest = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            selfTest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test");
            using var response = await client.SendAsync(selfTest);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("viaVpn").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("failedHop", out var failed) && failed.ValueKind == JsonValueKind.String && failed.GetString() is { Length: > 0 });
            Assert.Equal("203.0.113.50", doc.RootElement.GetProperty("ip").GetString());
            Assert.Equal("Testville", doc.RootElement.GetProperty("city").GetString());
            Assert.Equal("TX", doc.RootElement.GetProperty("region").GetString());
            Assert.Equal("Testland", doc.RootElement.GetProperty("country").GetString());
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: true, "Testville, TX, Testland");
            Assert.Equal(8, doc.RootElement.GetProperty("hops").GetArrayLength());
            AssertHop(doc, VpnSelfTest.HopVpnEnabled, ok: true);
            AssertHop(doc, VpnSelfTest.HopProfileReadable, ok: true);
            AssertHop(doc, VpnSelfTest.HopConfValid, ok: true);
            AssertHop(doc, VpnSelfTest.HopConnectionId, ok: true);
            AssertHop(doc, VpnSelfTest.HopTunnelConnected, ok: true);
            AssertHop(doc, VpnSelfTest.HopExitReady, ok: true);
            AssertHop(doc, VpnSelfTest.HopProxyOpen, ok: true);
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: true);
            var confDetail = doc.RootElement.GetProperty("hops").EnumerateArray()
                .First(h => h.GetProperty("id").GetString() == VpnSelfTest.HopConfValid)
                .GetProperty("detail").GetString();
            Assert.Contains("51820", confDetail, StringComparison.Ordinal);
            Assert.DoesNotContain("PrivateKey", confDetail, StringComparison.Ordinal);
            Assert.NotNull(fake.LastProxyUrl);
            Assert.StartsWith("http://127.0.0.1:", fake.LastProxyUrl!.AbsoluteUri, StringComparison.Ordinal);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    public async Task SelfTest_WhenProbeReturns429ViaVpn_FollowsTheGuardAndRefuses()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — a 429 from the echo host gives the guard no echo, so /play would be refused; diagnostics say the same.
            var fake = new RecordingVpnSelfTestProbe(
                new VpnSelfTestProbeResult(
                    false,
                    true,
                    null,
                    null,
                    null,
                    null,
                    "probe returned 429 from ifconfig.co",
                    StatusCode: 429));
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(fake);
                });
            });
            var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-self-test-429";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-429");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            // Act
            using var selfTest = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            selfTest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-429");
            using var response = await client.SendAsync(selfTest);

            // Assert
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("viaVpn").GetBoolean());
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: false, VpnEgressGuard.UnverifiedReason);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public async Task SelfTest_WhenProbeFails_NamesEgressProbeHop()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — error text mentioning 429 must not pass without StatusCode 429.
            var fake = new RecordingVpnSelfTestProbe(
                new VpnSelfTestProbeResult(
                    false,
                    true,
                    null,
                    null,
                    null,
                    null,
                    "tunnel CONNECT failed: upstream said 429 Too Many Requests",
                    StatusCode: 502));
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(fake);
                });
            });
            var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-self-test-probe-fail";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-probe-fail");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            // Act
            using var selfTest = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            selfTest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-probe-fail");
            using var response = await client.SendAsync(selfTest);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("viaVpn").GetBoolean());
            Assert.Equal(VpnSelfTest.HopEgressProbe, doc.RootElement.GetProperty("failedHop").GetString());
            Assert.Contains("CONNECT", doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            AssertHop(doc, VpnSelfTest.HopProxyOpen, ok: true);
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: false);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public async Task SelfTest_WhenNoNetworkIsKnownOnEitherSide_RefusesLikeTheGuardWithTheSameReason()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — neither the exit echo nor the host echo has an ASN: the guard refuses, so must diagnostics.
            var fake = new RecordingVpnSelfTestProbe(
                new VpnSelfTestProbeResult(true, true, "203.0.113.50", null, null, "Testland", null, AsnSource: "none"),
                new VpnSelfTestProbeResult(true, false, "198.51.100.7", null, null, "Hostland", null, AsnSource: "none"));
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(fake);
                });
            });
            var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-self-test-no-asn";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-no-asn");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            // Act
            using var selfTest = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            selfTest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-no-asn");
            using var response = await client.SendAsync(selfTest);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            using var doc = JsonDocument.Parse(body);
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("viaVpn").GetBoolean());
            Assert.Equal(VpnSelfTest.HopEgressProbe, doc.RootElement.GetProperty("failedHop").GetString());
            Assert.StartsWith(VpnEgressGuard.ExitNetworkUnknownReason, doc.RootElement.GetProperty("error").GetString(), StringComparison.Ordinal);
            AssertHop(doc, VpnSelfTest.HopProxyOpen, ok: true);
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: false);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-MSG-04")]
    public async Task SelfTest_WhenTheExitAsnIsUnknownButItsIpDiffersFromTheHost_PassesLikeTheGuard()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — the exit echo has no ASN, the host's is known and the IPs differ: the hybrid rule (#41) accepts, so must diagnostics.
            var fake = new RecordingVpnSelfTestProbe(
                new VpnSelfTestProbeResult(true, true, "2001:db8::1:e01d", null, null, "The Netherlands", null, CountryIso: "NL", AsnSource: "none"));
            await using var factory = _factory.WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IVpnSelfTestProbe>();
                    services.AddSingleton<IVpnSelfTestProbe>(fake);
                });
            });
            var client = factory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            using var put = await client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "viewer-self-test-hybrid";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-hybrid");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            // Act
            using var selfTest = new HttpRequestMessage(HttpMethod.Post, "/vpn/self-test");
            selfTest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-self-test-hybrid");
            using var response = await client.SendAsync(selfTest);
            var body = await response.Content.ReadAsStringAsync();

            // Assert
            using var doc = JsonDocument.Parse(body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            AssertHop(doc, VpnSelfTest.HopEgressProbe, ok: true);
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    private static void AssertHop(JsonDocument doc, string id, bool ok, string? detailContains = null)
    {
        var hops = doc.RootElement.GetProperty("hops");
        JsonElement? match = null;
        foreach (var hop in hops.EnumerateArray())
        {
            if (hop.GetProperty("id").GetString() == id)
            {
                match = hop;
                break;
            }
        }

        Assert.True(match.HasValue, "missing hop " + id);
        Assert.Equal(ok, match!.Value.GetProperty("ok").GetBoolean());
        if (detailContains is not null)
        {
            Assert.Contains(detailContains, match.Value.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class RecordingVpnSelfTestProbe(VpnSelfTestProbeResult? result = null, VpnSelfTestProbeResult? host = null) : IVpnSelfTestProbe
    {
        public Uri? LastProxyUrl { get; private set; }

        public VpnEgressProbeMode LastMode { get; private set; }

        public Task<VpnSelfTestProbeResult> ProbeAsync(
            Uri? proxyUrl,
            VpnEgressProbeMode mode,
            CancellationToken cancellationToken)
        {
            if (proxyUrl is null)
            {
                // This host's own direct egress, which the guard compares the VPN exit with.
                return Task.FromResult(host ?? new VpnSelfTestProbeResult(
                    true, false, "198.51.100.7", "Hostville", "HX", "Hostland", null, Asn: "AS64500", AsnOrg: "Host Net", CountryIso: "HL"));
            }

            LastProxyUrl = proxyUrl;
            LastMode = mode;
            return Task.FromResult(result ?? new VpnSelfTestProbeResult(
                true,
                true,
                "203.0.113.50",
                "Testville",
                "TX",
                "Testland",
                null,
                Asn: "AS64501",
                AsnOrg: "Exit Net",
                CountryIso: "TL"));
        }
    }

    [Fact(Timeout = 30000)]
    [Trait("Protocol", "SRV-KEY-01")]
    public async Task Profile_Put_WhenExitReady_Returns409UnlessTakeover()
    {
        await ClearProfile();
        WebSocket? socket = null;
        try
        {
            // Arrange — first Client stores, enables, and marks the exit ready.
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            using var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var ws = _factory.Server.CreateWebSocketClient();
            ws.ConfigureRequest = request =>
            {
                request.Headers["X-Vardy-Connection"] = "owner-exit";
                request.Headers[VpnSession.TunnelTokenHeader] = token!;
            };
            var uri = new UriBuilder(_factory.Server.BaseAddress!) { Scheme = "ws", Path = "/vpn/tunnel" }.Uri;
            socket = await ws.ConnectAsync(uri, connectCts.Token);

            using var readyRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
            readyRequest.Headers.TryAddWithoutValidation("X-Vardy-Connection", "owner-exit");
            readyRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            readyRequest.Content = JsonContent.Create(new { ready = true });
            using var ready = await _client.SendAsync(readyRequest);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

            // Act — second Client tries to store/enable the same Mullvad key without takeover.
            using var conflictPut = await _client.PutAsJsonAsync(
                "/vpn/profile",
                new { conf = SampleConf(Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray())) });
            using var conflictEnable = await _client.PostAsJsonAsync(
                "/vpn/enable",
                new { listenHost = "192.168.55.21", listenPort = 48733 });
            using var takeoverPut = await _client.PutAsJsonAsync(
                "/vpn/profile",
                new { conf = SampleConf(Convert.ToBase64String(Enumerable.Repeat((byte)3, 32).ToArray())), takeover = true });

            // Assert
            Assert.Equal(HttpStatusCode.Conflict, conflictPut.StatusCode);
            using var conflictDoc = JsonDocument.Parse(await conflictPut.Content.ReadAsStringAsync());
            Assert.Equal(VpnSession.ExitInUseError, conflictDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal("Blue Heron", conflictDoc.RootElement.GetProperty("exitDevice").GetString());
            Assert.Equal(HttpStatusCode.Conflict, conflictEnable.StatusCode);
            Assert.Equal(HttpStatusCode.OK, takeoverPut.StatusCode);
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.False(afterDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.False(afterDoc.RootElement.GetProperty("exitReady").GetBoolean());
        }
        finally
        {
            if (socket is not null && socket.State == WebSocketState.Open)
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
                {
                }
            }

            socket?.Dispose();
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-01")]
    public async Task Profile_Put_WhenEnabledButNotReady_Returns409WithoutTakeover()
    {
        await ClearProfile();
        try
        {
            // Arrange — claimed (enabled) but owner has not marked ready yet / WS blip.
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var ownerToken = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(ownerToken));

            // Act — second Client must not overwrite or rotate without token/takeover.
            using var conflictPut = await _client.PutAsJsonAsync(
                "/vpn/profile",
                new { conf = SampleConf(Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray())) });
            using var stealEnable = await _client.PostAsJsonAsync(
                "/vpn/enable",
                new { listenHost = "192.168.55.22", listenPort = 48734 });
            using var rotateRequest = new HttpRequestMessage(HttpMethod.Post, "/vpn/enable")
            {
                Content = JsonContent.Create(new { listenHost = "192.168.55.22", listenPort = 48734 })
            };
            rotateRequest.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, ownerToken!);
            using var rotateEnable = await _client.SendAsync(rotateRequest);

            // Assert — PUT and tokenless enable blocked; same-token rotate keeps the claim.
            Assert.Equal(HttpStatusCode.Conflict, conflictPut.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, stealEnable.StatusCode);
            using var stealDoc = JsonDocument.Parse(await stealEnable.Content.ReadAsStringAsync());
            Assert.Equal(VpnSession.ExitInUseError, stealDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal(HttpStatusCode.OK, rotateEnable.StatusCode);
            using var rotateDoc = JsonDocument.Parse(await rotateEnable.Content.ReadAsStringAsync());
            Assert.Equal(ownerToken, rotateDoc.RootElement.GetProperty("tunnelToken").GetString());
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.True(afterDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("192.168.55.22", afterDoc.RootElement.GetProperty("listenHost").GetString());
            Assert.True(afterDoc.RootElement.GetProperty("tunnelToken").ValueKind == JsonValueKind.Null);
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-02")]
    public async Task DisableAndDelete_WhenEnabled_RequireTakeoverOrToken()
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();
            Assert.False(string.IsNullOrWhiteSpace(token));

            // Act — stranger disable/delete refused; takeover disable then takeover delete succeed.
            using var refuseDisable = await _client.PostAsJsonAsync("/vpn/disable", new { });
            using var refuseDelete = await _client.DeleteAsync("/vpn/profile");
            using var takeoverDisable = await _client.PostAsJsonAsync("/vpn/disable", new { takeover = true });
            using var enableAgain = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enableAgain.StatusCode);
            using var takeoverDelete = await _client.DeleteAsync("/vpn/profile?takeover=true");

            // Assert
            Assert.Equal(HttpStatusCode.Conflict, refuseDisable.StatusCode);
            using var refuseDoc = JsonDocument.Parse(await refuseDisable.Content.ReadAsStringAsync());
            Assert.Equal(VpnSession.ExitInUseError, refuseDoc.RootElement.GetProperty("error").GetString());
            Assert.Equal("Blue Heron", refuseDoc.RootElement.GetProperty("exitDevice").GetString());
            Assert.Equal(HttpStatusCode.Conflict, refuseDelete.StatusCode);
            Assert.Equal(HttpStatusCode.OK, takeoverDisable.StatusCode);
            Assert.Equal(HttpStatusCode.OK, takeoverDelete.StatusCode);
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.False(afterDoc.RootElement.GetProperty("hasProfile").GetBoolean());
            Assert.False(afterDoc.RootElement.GetProperty("enabled").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    [Fact]
    [Trait("Protocol", "SRV-KEY-02")]
    public async Task Disable_WhenEnabled_AllowsOwnerToken()
    {
        await ClearProfile();
        try
        {
            // Arrange
            using var put = await _client.PutAsJsonAsync("/vpn/profile", new { conf = SampleConf(Convert.ToBase64String(new byte[32])) });
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            using var enable = await _client.PostAsJsonAsync("/vpn/enable", new { listenHost = ListenHost, listenPort = 48732 });
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            var token = JsonDocument.Parse(await enable.Content.ReadAsStringAsync()).RootElement.GetProperty("tunnelToken").GetString();

            // Act
            using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/disable")
            {
                Content = JsonContent.Create(new { })
            };
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token!);
            using var disable = await _client.SendAsync(request);

            // Assert
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            using var after = await _client.GetAsync("/vpn");
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.False(afterDoc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.True(afterDoc.RootElement.GetProperty("hasProfile").GetBoolean());
        }
        finally
        {
            await ClearProfile();
        }
    }

    private async Task<HttpResponseMessage> PostReady(string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/ready");
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", "viewer-blue-heron");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.TryAddWithoutValidation(VpnSession.TunnelTokenHeader, token);
        }

        request.Content = JsonContent.Create(new { ready = true });
        return await _client.SendAsync(request);
    }

    private async Task ClearProfile()
    {
        using var response = await _client.DeleteAsync("/vpn/profile?takeover=true");
    }

    private static string SampleConf(string privateKey)
    {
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
}

public sealed class VpnAuthTests : IClassFixture<LocalServiceAuthRequiredWebApplicationFactory>
{
    private readonly HttpClient _client;

    public VpnAuthTests(LocalServiceAuthRequiredWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-01")]
    public async Task GetVpn_WithoutBearer_ReturnsUnauthorized()
    {
        // Arrange
        using var request = new HttpRequestMessage(HttpMethod.Get, "/vpn");

        // Act
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("tunnelToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("listenHost", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exitCertSha256", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-01")]
    public async Task GetVpn_WithAnInvalidBearer_ReturnsUnauthorizedAndNoExitDetails()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/vpn");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "not-a-valid-access-token");

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("tunnelToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("listenHost", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exitCertSha256", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-01")]
    public async Task Enable_WithoutBearer_ReturnsUnauthorizedAndNoTunnelToken()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/vpn/enable")
        {
            Content = JsonContent.Create(new { listenHost = "192.168.1.10", listenPort = 48732 })
        };

        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.DoesNotContain("tunnelToken", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("exitCertSha256", body, StringComparison.OrdinalIgnoreCase);
    }
}
