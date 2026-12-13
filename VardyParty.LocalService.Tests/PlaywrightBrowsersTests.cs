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
    }}
