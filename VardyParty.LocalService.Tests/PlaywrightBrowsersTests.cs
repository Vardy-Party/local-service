using System.Text.Json;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class PlaywrightBrowsersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-pw-browsers-test", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void HasLaunchableHeadlessShell_WhenTheFolderIsMissing_IsFalse()
    {
        // Arrange
        var path = Path.Combine(_root, "absent");

        // Act
        var found = PlaywrightBrowsers.HasLaunchableHeadlessShell(path);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public void HasLaunchableHeadlessShell_WhenOnlyManifestsWereCopied_IsFalse()
    {
        // Arrange — what a publish that drops *.exe leaves behind.
        var shell = Path.Combine(_root, "chromium_headless_shell-1208", "chrome-headless-shell-win64", "resources");
        Directory.CreateDirectory(shell);
        File.WriteAllText(Path.Combine(shell, "manifest.json"), "{}");

        // Act
        var found = PlaywrightBrowsers.HasLaunchableHeadlessShell(_root);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData("chrome-headless-shell.exe")]
    [InlineData("chrome-headless-shell")]
    public void HasLaunchableHeadlessShell_WhenTheExecutableIsPresent_IsTrue(string executable)
    {
        // Arrange
        var shell = Path.Combine(_root, "chromium_headless_shell-1208", "chrome-headless-shell-win64");
        Directory.CreateDirectory(shell);
        File.WriteAllBytes(Path.Combine(shell, executable), [1, 2, 3]);

        // Act
        var found = PlaywrightBrowsers.HasLaunchableHeadlessShell(_root);

        // Assert
        Assert.True(found);
    }

    [Fact]
    public void HasLaunchableHeadlessShell_WhenTheExecutableIsEmpty_IsFalse()
    {
        // Arrange — an install that stopped half way leaves a zero-byte file.
        var shell = Path.Combine(_root, "chromium_headless_shell-1208", "chrome-headless-shell-win64");
        Directory.CreateDirectory(shell);
        File.WriteAllBytes(Path.Combine(shell, "chrome-headless-shell.exe"), []);

        // Act
        var found = PlaywrightBrowsers.HasLaunchableHeadlessShell(_root);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public void HeadlessShellFolderPrefix_MatchesThePinnedPlaywrightManifest()
    {
        // Arrange — the browsers.json that ships inside the pinned Microsoft.Playwright package.
        var manifestPath = Path.Combine(AppContext.BaseDirectory, ".playwright", "package", "browsers.json");
        Assert.True(File.Exists(manifestPath), "Microsoft.Playwright's browsers.json was not copied to the test output");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var entry = manifest.RootElement.GetProperty("browsers").EnumerateArray()
            .FirstOrDefault(b => b.GetProperty("name").GetString() == "chromium-headless-shell");

        // Act
        var folderName = entry.ValueKind == JsonValueKind.Undefined
            ? null
            : $"{entry.GetProperty("name").GetString()!.Replace('-', '_')}-{entry.GetProperty("revision").GetString()}";
        var installed = Path.Combine(_root, folderName ?? "missing", "chrome-headless-shell-win64");
        Directory.CreateDirectory(installed);
        File.WriteAllBytes(Path.Combine(installed, "chrome-headless-shell.exe"), [1]);

        // Assert — a Playwright bump that renames the folder fails here instead of reinstalling on every start.
        Assert.NotNull(folderName);
        Assert.StartsWith(PlaywrightBrowsers.HeadlessShellFolderPrefix, folderName);
        Assert.True(PlaywrightBrowsers.HasLaunchableHeadlessShell(_root));
    
    }

    private void Put(string folder, string relativeExecutable, byte[]? content = null)
    {
        var file = Path.Combine(_root, folder, relativeExecutable);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content ?? [1, 2, 3]);
    }

    [Theory]
    [InlineData("chromium-1208", "chrome-win64", "chrome.exe")]
    [InlineData("chromium-1208", "chrome-linux64", "chrome")]
    [InlineData("chromium-1208", "chrome-linux", "chrome")]
    [InlineData("CHROMIUM-1208", "chrome-win", "chrome.exe")]
    public void HasLaunchableChromium_WhenTheFullBuildExecutableIsPresent_IsTrue(string folder, string platformFolder, string executable)
    {
        // Arrange
        Put(folder, Path.Combine(platformFolder, executable));

        // Act
        var found = PlaywrightBrowsers.HasLaunchableChromium(_root);

        // Assert
        Assert.True(found);
    }

    [Fact]
    public void HasLaunchableChromium_WhenTheFolderIsMissing_IsFalse()
    {
        // Arrange
        var path = Path.Combine(_root, "absent");

        // Act
        var found = PlaywrightBrowsers.HasLaunchableChromium(path);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public void HasLaunchableChromium_WhenOnlyTheHeadlessShellIsInstalled_IsFalse()
    {
        // Arrange
        Put("chromium_headless_shell-1208", Path.Combine("chrome-headless-shell-linux64", "chrome-headless-shell"));

        // Act
        var found = PlaywrightBrowsers.HasLaunchableChromium(_root);

        // Assert
        Assert.False(found);
    }

    [Fact]
    public void HasLaunchableChromium_WhenTheExecutableIsEmpty_IsFalse()
    {
        // Arrange — a download that stopped half way.
        Put("chromium-1208", Path.Combine("chrome-linux64", "chrome"), []);

        // Act
        var found = PlaywrightBrowsers.HasLaunchableChromium(_root);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData("chromium-1208", "locales", "en-US.pak")]
    [InlineData("chromium-tip-of-tree-1208", "chrome-linux64", "chrome")]
    [InlineData("chromium-1208", "chrome-solaris", "chrome")]
    public void HasLaunchableChromium_WhenTheFolderIsPartialOrNotTheFullBuild_IsFalse(string folder, string platformFolder, string file)
    {
        // Arrange — manifests only, a different browser build, or a platform folder V2 does not look in.
        Put(folder, Path.Combine(platformFolder, file));

        // Act
        var found = PlaywrightBrowsers.HasLaunchableChromium(_root);

        // Assert
        Assert.False(found);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public void NeedsInstall_IsTrueWhenEitherBuildIsMissing(bool shell, bool chromium, bool expected)
    {
        // Arrange
        if (shell) Put("chromium_headless_shell-1208", Path.Combine("chrome-headless-shell-linux64", "chrome-headless-shell"));
        if (chromium) Put("chromium-1208", Path.Combine("chrome-linux64", "chrome"));

        // Act
        var needed = PlaywrightBrowsers.NeedsInstall(_root);

        // Assert
        Assert.Equal(expected, needed);
    }

    [Fact]
    public void FullBuildFolder_MatchesThePinnedPlaywrightManifest()
    {
        // Arrange — the browsers.json inside the pinned Microsoft.Playwright package.
        var manifestPath = Path.Combine(AppContext.BaseDirectory, ".playwright", "package", "browsers.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var entry = manifest.RootElement.GetProperty("browsers").EnumerateArray()
            .FirstOrDefault(b => b.GetProperty("name").GetString() == "chromium");

        // Act
        var folderName = entry.ValueKind == JsonValueKind.Undefined ? null : $"chromium-{entry.GetProperty("revision").GetString()}";
        Put(folderName ?? "missing", Path.Combine("chrome-linux64", "chrome"));

        // Assert — a Playwright bump that renames the folder fails here instead of reinstalling on every start.
        Assert.NotNull(folderName);
        Assert.True(PlaywrightBrowsers.HasLaunchableChromium(_root));
    }
}
