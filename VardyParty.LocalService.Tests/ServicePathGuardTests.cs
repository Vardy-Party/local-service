using System.Diagnostics;
using System.Runtime.InteropServices;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The sealed-store guard compares canonical paths: link, device-prefix, UNC, 8.3 and case spellings of the
/// production profile are all refused. Each test builds a fictional "production" store in a temp directory.
/// </summary>
public sealed class ServicePathGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vpn-guard-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _links = [];

    public ServicePathGuardTests()
    {
        Directory.CreateDirectory(ProductionDirectory);
        Directory.CreateDirectory(Path.Combine(_root, "elsewhere"));
    }

    private string ProductionDirectory => Path.Combine(_root, "Fictional Service Store");

    private string ProductionFile => Path.Combine(ProductionDirectory, "vpn-profile.dat");

    public void Dispose()
    {
        foreach (var link in _links.Where(Directory.Exists))
        {
            Directory.Delete(link);
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Guard_RefusesTheProductionFileDirectoryAndAnythingUnderIt()
    {
        // Arrange
        var inside = Path.Combine(ProductionDirectory, "nested", "other.dat");

        // Act
        var file = VpnDevProfile.PointsIntoServiceStore(ProductionFile, ProductionFile, []);
        var nested = VpnDevProfile.PointsIntoServiceStore(inside, ProductionFile, []);
        var directory = VpnDevProfile.PointsIntoServiceStore(ProductionDirectory, ProductionFile, []);

        // Assert
        Assert.True(file);
        Assert.True(nested);
        Assert.True(directory);
    }

    [Fact]
    public void Guard_KeepsAPathOutsideTheStoreAndASiblingWithTheSamePrefix()
    {
        // Arrange
        var elsewhere = Path.Combine(_root, "elsewhere", "vpn-profile.dat");
        var samePrefix = ProductionDirectory + "-dev" + Path.DirectorySeparatorChar + "vpn-profile.dat";

        // Act
        var outside = VpnDevProfile.PointsIntoServiceStore(elsewhere, ProductionFile, []);
        var sibling = VpnDevProfile.PointsIntoServiceStore(samePrefix, ProductionFile, []);

        // Assert
        Assert.False(outside);
        Assert.False(sibling);
    }

    [Fact]
    public void Guard_RefusesTheExtraProtectedDirectory()
    {
        // Arrange
        var keyDirectory = Path.Combine(_root, "keys");
        var key = Path.Combine(keyDirectory, "service.key");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(key, ProductionFile, [keyDirectory]);

        // Assert
        Assert.True(refused);
    }

    [Fact]
    public void Guard_RefusesASymbolicLinkOrJunctionToTheStoreDirectory()
    {
        // Arrange
        var alias = Link(Path.Combine(_root, "alias"), ProductionDirectory);
        var viaAlias = Path.Combine(alias, "vpn-profile.dat");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(viaAlias, ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Fact]
    public void Guard_RefusesTheProductionFileSpelledThroughAnAliasOfItsParent()
    {
        // Arrange: the macOS shape, where /var is a link to /private/var and the file exists under either name.
        var realParent = Path.Combine(_root, "private");
        Directory.CreateDirectory(Path.Combine(realParent, "lib", "service"));
        var aliasParent = Link(Path.Combine(_root, "var"), realParent);
        var production = Path.Combine(aliasParent, "lib", "service", "vpn-profile.dat");
        var spelledByRealPath = Path.Combine(realParent, "lib", "service", "vpn-profile.dat");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(spelledByRealPath, production, []);
        var other = VpnDevProfile.PointsIntoServiceStore(Path.Combine(realParent, "lib", "vpn-profile.dat"), production, []);

        // Assert
        Assert.True(refused);
        Assert.False(other);
    }

    [Fact]
    public void Guard_KeepsALinkThatLeadsOutsideTheStore()
    {
        // Arrange
        var alias = Link(Path.Combine(_root, "alias-out"), Path.Combine(_root, "elsewhere"));

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(Path.Combine(alias, "vpn-profile.dat"), ProductionFile, []);

        // Assert
        Assert.False(refused);
    }

    [Fact]
    public void Guard_RefusesAFileSymbolicLinkToTheProductionFile()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return; // Creating a file symbolic link needs a privilege an ordinary test run does not have.
        }

        File.WriteAllText(ProductionFile, "fictional");
        var link = Path.Combine(_root, "elsewhere", "profile-link.dat");
        File.CreateSymbolicLink(link, ProductionFile);

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(link, ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Fact]
    public void Guard_RefusesALinkLoopBecauseItCannotBeShownToBeElsewhere()
    {
        // Arrange
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var a = Path.Combine(_root, "loop-a");
        var b = Path.Combine(_root, "loop-b");
        Directory.CreateSymbolicLink(a, b);
        Directory.CreateSymbolicLink(b, a);

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(Path.Combine(a, "x.dat"), ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Fact]
    public void Guard_ComparesCaseAsTheFileSystemDefaultDoes()
    {
        // Arrange
        var shouted = ProductionFile.ToUpperInvariant();
        var caseInsensitive = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(shouted, ProductionFile, []);

        // Assert
        Assert.Equal(caseInsensitive, refused);
    }

    [Theory]
    [InlineData(@"\\?\")]
    [InlineData(@"\\.\")]
    [InlineData(@"\??\")]
    public void Guard_OnWindows_RefusesTheProductionFileWithADevicePrefix(string prefix)
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var spelled = prefix + ProductionFile;
        var elsewhere = prefix + Path.Combine(_root, "elsewhere", "vpn-profile.dat");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(spelled, ProductionFile, []);
        var kept = VpnDevProfile.PointsIntoServiceStore(elsewhere, ProductionFile, []);

        // Assert
        Assert.True(refused);
        Assert.False(kept);
    }

    [Theory]
    [InlineData(@"\\localhost\C$\ProgramData\VardyParty\vpn-profile.dat")]
    [InlineData(@"\\fictional-host\share\vpn-profile.dat")]
    [InlineData(@"\\?\UNC\fictional-host\share\vpn-profile.dat")]
    [InlineData("//fictional-host/share/vpn-profile.dat")]
    public void Guard_OnWindows_RefusesAnyUncRoot(string unc)
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(unc, ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Theory]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolume3\ProgramData\x\vpn-profile.dat")]
    [InlineData(@"\\.\GLOBALROOT\Device\HarddiskVolume3\ProgramData\x\vpn-profile.dat")]
    [InlineData(@"\??\GLOBALROOT\Device\HarddiskVolume3\ProgramData\x\vpn-profile.dat")]
    [InlineData(@"\\?\Volume{00000000-0000-0000-0000-000000000000}\ProgramData\x\vpn-profile.dat")]
    [InlineData(@"\\.\Volume{00000000-0000-0000-0000-000000000000}\x\vpn-profile.dat")]
    [InlineData(@"\??\Volume{00000000-0000-0000-0000-000000000000}\x\vpn-profile.dat")]
    [InlineData(@"\\?\relative\vpn-profile.dat")]
    public void Guard_OnWindows_RefusesDevicePrefixedNamesThatAreNotDrivePaths(string spelled)
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(spelled, ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Fact]
    public void Guard_OnWindows_StillAllowsAnOrdinaryDrivePathOutsideTheStore()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var plain = Path.Combine(_root, "elsewhere", "vpn-profile.dat");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(plain, ProductionFile, []);

        // Assert
        Assert.False(refused);
    }

    [Fact]
    public void Guard_OnWindows_RefusesAnEightDotThreeSpellingOfTheStore()
    {
        // Arrange
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var shortDirectory = ShortPath(ProductionDirectory);
        if (string.Equals(shortDirectory, ProductionDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return; // 8.3 name generation is disabled on this volume, so there is no short spelling to test.
        }

        var viaShortName = Path.Combine(shortDirectory, "vpn-profile.dat");

        // Act
        var refused = VpnDevProfile.PointsIntoServiceStore(viaShortName, ProductionFile, []);

        // Assert
        Assert.True(refused);
    }

    [Theory]
    [InlineData(@"\\?\C:\a\b", true, @"C:\a\b")]
    [InlineData(@"\\.\C:\a\b", true, @"C:\a\b")]
    [InlineData(@"\??\C:\a\b", true, @"C:\a\b")]
    [InlineData("//?/C:/a/b", true, @"C:\a\b")]
    [InlineData(@"C:\a\b", true, @"C:\a\b")]
    [InlineData(@"\\?\UNC\host\share\a", false, @"\\?\UNC\host\share\a")]
    [InlineData(@"\\?\unc\host\share\a", false, @"\\?\unc\host\share\a")]
    public void TryStripDevicePrefix_RemovesTheDevicePrefixAndRejectsUnc(string path, bool ok, string expected)
    {
        // Arrange / Act
        var result = ServicePathCanonicalizer.TryStripDevicePrefix(path, out var stripped);

        // Assert
        Assert.Equal(ok, result);
        Assert.Equal(expected, ok ? stripped : path);
    }

    private string Link(string link, string target)
    {
        if (OperatingSystem.IsWindows())
        {
            // A junction needs no privilege; a directory symbolic link does.
            var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        else
        {
            Directory.CreateSymbolicLink(link, target);
        }

        _links.Add(link);
        return link;
    }

    private static string ShortPath(string path)
    {
        var buffer = new char[1024];
        var length = GetShortPathName(path, buffer, buffer.Length);
        return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetShortPathNameW")]
    private static extern uint GetShortPathName(string longPath, [Out] char[] shortPath, int bufferLength);
}
