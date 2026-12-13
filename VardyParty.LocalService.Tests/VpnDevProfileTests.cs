using System.Text;
using Microsoft.Extensions.Configuration;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The Vpn:DevUserProfile switch lets a source run as a normal user test VPN-gated resolving
/// against a separate profile. It must never reach the sealed service store.
/// </summary>
public sealed class VpnDevProfileTests : IDisposable
{
    private const string Conf = "[Interface]\nPrivateKey = AAAA-fictional-key\nAddress = 10.64.0.2/32\n";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vardy-vpn-dev-test", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Resolve_WhenSwitchIsOff_StaysOffEvenForANormalUser()
    {
        // Arrange
        Func<bool> notService = () => false;

        // Act
        var decision = VpnDevProfile.Resolve(requested: false, notService, configuredPath: null);

        // Assert
        Assert.False(decision.Active);
        Assert.False(decision.IgnoredBecauseService);
        Assert.Null(decision.ProfilePath);
    }

    [Fact]
    public void Resolve_WhenOnForANormalUser_UsesTheSeparateUserOwnedPath()
    {
        // Arrange
        Func<bool> notService = () => false;

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, notService, configuredPath: null);

        // Assert
        Assert.True(decision.Active);
        Assert.Equal(VpnDevProfile.DefaultDevFilePath(), decision.ProfilePath);
        Assert.NotEqual(VpnProfileStore.DefaultFilePath(), decision.ProfilePath);
        Assert.Contains("dev", decision.ProfilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.False(
            decision.ProfilePath!.StartsWith(Path.GetDirectoryName(VpnProfileStore.DefaultFilePath())!, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Resolve_WhenAProfilePathIsConfigured_ThatPathWins()
    {
        // Arrange
        var configured = Path.Combine(_directory, "custom", "vpn-profile.dat");

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, () => false, configured);

        // Assert
        Assert.True(decision.Active);
        Assert.Equal(configured, decision.ProfilePath);
    }

    [Fact]
    public void Resolve_WhenTheProcessIsTheServiceAccount_IgnoresTheSwitch()
    {
        // Arrange
        Func<bool> isService = () => true;

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, isService, configuredPath: Path.Combine(_directory, "x.dat"));

        // Assert
        Assert.False(decision.Active);
        Assert.True(decision.IgnoredBecauseService);
        Assert.Null(decision.ProfilePath);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    public void CapabilityGate_AdvertisesVpnForTestHostDevModeOrService(bool testingHost, bool devProfile, bool isService, bool expected)
    {
        // Arrange
        Func<bool> serviceSeam = () => isService;

        // Act
        var gate = VpnCapabilityGate.ForHost(testingHost, devProfile, serviceSeam);

        // Assert
        Assert.Equal(expected, gate.Enabled);
    }

    [Fact]
    public void DevStore_AsANormalUser_SavesAndReadsAtTheDevPathWithoutTouchingTheServiceStore()
    {
        // Arrange
        var production = VpnProfileStore.DefaultFilePath();
        var existedBefore = File.Exists(production);
        var writtenBefore = existedBefore ? File.GetLastWriteTimeUtc(production) : default;
        var path = Path.Combine(_directory, "vpn-profile.dat");
        var store = new VpnProfileStore(
            path,
            new VpnProfileProtector(new DevUserVpnKeySeal(DevUserVpnKeySeal.KeyPathFor(path))),
            sealToService: false);
        var profile = new VpnStoredProfile(Conf, "Fictional Device", "Fictional Server", "100.64.0.0", true, null, null, null);

        // Act
        store.Save(profile);
        var read = store.Read();

        // Assert
        Assert.Equal(Conf, read.Profile?.Conf);
        Assert.True(File.Exists(path));
        Assert.DoesNotContain("PrivateKey", Encoding.UTF8.GetString(File.ReadAllBytes(path)), StringComparison.Ordinal);
        Assert.Equal(existedBefore, File.Exists(production));
        if (existedBefore)
        {
            Assert.Equal(writtenBefore, File.GetLastWriteTimeUtc(production));
        }
    }

    [NotServiceProcessFact]
    public void SealedStore_WithTheSwitchOff_StillRefusesANormalUser()
    {
        // Arrange
        var path = Path.Combine(_directory, "sealed", "vpn-profile.dat");
        var store = new VpnProfileStore(path, new VpnProfileProtector(new EphemeralVpnKeySeal()), sealToService: true);
        var profile = new VpnStoredProfile(Conf, "Fictional Device", "Fictional Server", "100.64.0.0", true, null, null, null);

        // Act
        var save = () => store.Save(profile);

        // Assert
        Assert.Throws<VpnProfileNotPermittedException>(save);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void DevKeySeal_ReturnsTheSameKeyOnLaterReadsAndKeepsItOutOfPlaintextOnWindows()
    {
        // Arrange
        var keyPath = Path.Combine(_directory, "vpn-key.dev.bin");

        // Act
        var first = new DevUserVpnKeySeal(keyPath).GetKey();
        var second = new DevUserVpnKeySeal(keyPath).GetKey();

        // Assert
        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);
        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(first, File.ReadAllBytes(keyPath));
        }
    }

    [Fact]
    public void RefusalFilter_NamesTheDeveloperSwitchInItsHint()
    {
        // Arrange
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "VardyParty.LocalService", "Compute", "VpnProfileRefusalFilter.cs"));

        // Act
        var mentionsSwitch = source.Contains(VpnDevProfile.ConfigKey, StringComparison.Ordinal);

        // Assert
        Assert.True(mentionsSwitch);
    }

    [Fact]
    public void Resolve_WhenTheConfiguredPathIsTheProductionFile_FallsBackToTheDevDefault()
    {
        // Arrange
        var production = VpnProfileStore.DefaultFilePath();

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, () => false, production);

        // Assert
        Assert.True(decision.Active);
        Assert.Equal(VpnDevProfile.DefaultDevFilePath(), decision.ProfilePath);
        Assert.Equal(production, decision.RefusedProductionPath);
    }

    [Fact]
    public void Resolve_WhenTheConfiguredPathIsUnderTheProductionDirectory_FallsBackToTheDevDefault()
    {
        // Arrange
        var underProduction = Path.Combine(Path.GetDirectoryName(VpnProfileStore.DefaultFilePath())!, "nested", "other.dat");

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, () => false, underProduction);

        // Assert
        Assert.Equal(VpnDevProfile.DefaultDevFilePath(), decision.ProfilePath);
        Assert.Equal(underProduction, decision.RefusedProductionPath);
    }

    [Fact]
    public void Resolve_WhenADotDotSpellingResolvesIntoTheProductionDirectory_FallsBackToTheDevDefault()
    {
        // Arrange
        var production = VpnProfileStore.DefaultFilePath();
        var productionDirectory = Path.GetDirectoryName(production)!;
        var traversal = Path.Combine(productionDirectory, "sub", "..", "..", Path.GetFileName(productionDirectory), "vpn-profile.dat");

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, () => false, traversal);

        // Assert
        Assert.Equal(VpnDevProfile.DefaultDevFilePath(), decision.ProfilePath);
        Assert.Equal(traversal, decision.RefusedProductionPath);
        Assert.NotEqual(production, decision.ProfilePath);
    }

    [Fact]
    public void Resolve_OnWindowsAndMacOS_ComparesTheProductionPathWithoutRegardToCase()
    {
        // Arrange
        var upper = VpnProfileStore.DefaultFilePath().ToUpperInvariant();

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(upper);

        // Assert
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), refused);
    }

    [Fact]
    public void Resolve_WhenTheConfiguredPathIsOutsideTheProductionStore_IsKept()
    {
        // Arrange
        var custom = Path.Combine(_directory, "elsewhere", "vpn-profile.dat");

        // Act
        var decision = VpnDevProfile.Resolve(requested: true, () => false, custom);

        // Assert
        Assert.Equal(custom, decision.ProfilePath);
        Assert.Null(decision.RefusedProductionPath);
    }

    [Fact]
    public void Resolve_WhenConfigurationIsEmpty_IsOff()
    {
        // Arrange
        var configuration = new ConfigurationBuilder().Build();

        // Act
        var decision = VpnDevProfile.Resolve(
            configuration.GetValue(VpnDevProfile.ConfigKey, false),
            VpnProfileAccess.IsServiceProcess,
            configuration["Vpn:ProfilePath"]);

        // Assert
        Assert.False(decision.Active);
        Assert.False(decision.IgnoredBecauseService);
    }

    [Fact]
    public void Wiring_ForAnActiveDecision_BuildsAnUnsealedStoreAndKeyBesideTheDevPath()
    {
        // Arrange
        var path = Path.Combine(_directory, "wired", "vpn-profile.dat");
        var decision = VpnDevProfile.Resolve(requested: true, () => false, path);
        var profile = new VpnStoredProfile(Conf, "Fictional Device", "Fictional Server", "100.64.0.0", true, null, null, null);

        // Act
        var seal = VpnDevProfile.CreateSeal(decision);
        var store = VpnDevProfile.CreateStore(decision, seal);
        store.Save(profile);

        // Assert
        Assert.Equal(path, store.FilePath);
        Assert.True(File.Exists(path));
        Assert.True(File.Exists(DevUserVpnKeySeal.KeyPathFor(path)));
        Assert.Equal(Conf, store.Read().Profile?.Conf);
    }

    [Fact]
    public void Wiring_ForAnInactiveDecision_Throws()
    {
        // Arrange
        var decision = VpnDevProfile.Resolve(requested: true, () => true, configuredPath: null);

        // Act
        var seal = () => VpnDevProfile.CreateSeal(decision);
        var store = () => VpnDevProfile.CreateStore(decision, new EphemeralVpnKeySeal());

        // Assert
        Assert.Throws<InvalidOperationException>(seal);
        Assert.Throws<InvalidOperationException>(store);
    }

    [Fact]
    public void ActiveWarning_SaysEncryptedAndNamesThePathAndNeverClaimsPlaintext()
    {
        // Arrange
        var template = VpnDevProfile.ActiveWarningTemplate;

        // Act
        var text = template.Replace("{VpnDevProfilePath}", "C:/fictional/dev/vpn-profile.dat");

        // Assert
        Assert.Contains("encrypted", text, StringComparison.Ordinal);
        Assert.Contains("C:/fictional/dev/vpn-profile.dat", text, StringComparison.Ordinal);
        Assert.Contains("never use on a shared machine", text, StringComparison.Ordinal);
        Assert.DoesNotContain("unsealed", text, StringComparison.OrdinalIgnoreCase);
    }

    [UnixDevKeyFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public void DevKeySeal_OnUnix_CreatesA0600KeyFileInA0700Directory()
    {
        // Arrange
        var keyPath = Path.Combine(_directory, "keys", "vpn-key.dev.bin");

        // Act
        new DevUserVpnKeySeal(keyPath).GetKey();

        // Assert
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(Path.GetDirectoryName(keyPath)!));
    }

    [Fact]
    public async Task DevKeySeal_WhenManyFirstCallsRace_AllGetTheSameKeyAndNoTempFileRemains()
    {
        // Arrange
        var keyPath = Path.Combine(_directory, "race", "vpn-key.dev.bin");

        // Act
        var keys = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => new DevUserVpnKeySeal(keyPath).GetKey())));

        // Assert
        Assert.All(keys, key => Assert.Equal(keys[0], key));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(keyPath)!));
    }

    [Fact]
    public void ShippedConfiguration_NeverEnablesTheDevProfileSwitch()
    {
        // Arrange: tracked files only, so a developer's own git-ignored appsettings.Local.json is out of scope by construction.
        var root = RepoRoot();
        var allowedToNameTheKey = new[]
        {
            Path.Combine("VardyParty.LocalService", "Compute", "VpnDevProfile.cs"),
            Path.Combine("VardyParty.LocalService", "Compute", "VpnProfileRefusalFilter.cs"),
            Path.Combine("VardyParty.LocalService.Tests", "VpnDevProfileTests.cs"),
            Path.Combine("VardyParty.LocalService.Tests", "ShippedConfigScanTests.cs"),
        }.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = ShippedConfigScan.TrackedFiles(root)
            .Where(ShippedConfigScan.IsScanned)
            .Where(f => !allowedToNameTheKey.Contains(f))
            .ToArray();

        // Act
        var offenders = files
            .Where(f => ShippedConfigScan.MentionsDevProfile(root, f))
            .ToArray();

        // Assert
        Assert.Contains(files, f => f.EndsWith("appsettings.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(Path.Combine("VardyParty.LocalService", "Program.cs"), files);
        Assert.Empty(offenders);
    }
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "VardyParty.LocalService.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

public sealed class UnixDevKeyFactAttribute : FactAttribute
{
    public UnixDevKeyFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Unix file modes are checked on Linux and macOS.";
        }
    }
}