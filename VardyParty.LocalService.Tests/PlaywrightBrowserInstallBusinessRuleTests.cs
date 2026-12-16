using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The startup install decision: V1 needs the headless shell, V2 needs the full chromium, and the
/// installer (a fake here, standing in for <c>playwright install chromium</c>) runs when either is missing.
/// </summary>
public sealed class PlaywrightBrowserInstallBusinessRuleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-pw-install-test", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void Put(string folder, string relativeExecutable)
    {
        var file = Path.Combine(_root, folder, relativeExecutable);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
    }

    private void PutShell() => Put("chromium_headless_shell-9001", Path.Combine("chrome-headless-shell-linux64", "chrome-headless-shell"));

    private void PutChromium() => Put("chromium-9001", Path.Combine("chrome-linux64", "chrome"));

    /// <summary>A fake installer that, like the real one, puts both builds on disk.</summary>
    private int InstallBoth(string[] args)
    {
        Calls.Add(string.Join(' ', args));
        PutShell();
        PutChromium();
        return 0;
    }

    private List<string> Calls { get; } = [];

    [Fact]
    public void AHostWithOnlyTheHeadlessShellStillGetsTheFullChromiumV2Needs()
    {
        // Arrange — an existing install or snap upgrade: V1's shell is there, V2's chromium is not.
        PutShell();

        // Act
        var ran = PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, new StringWriter(), new StringWriter());

        // Assert
        Assert.True(ran);
        Assert.Equal(["install chromium"], Calls);
        Assert.True(PlaywrightBrowsers.HasLaunchableChromium(_root));
        Assert.True(PlaywrightBrowsers.HasLaunchableHeadlessShell(_root));
    }

    [Fact]
    public void AHostWithBothBuildsDownloadsNothing_AndStaysThatWayOnTheNextStart()
    {
        // Arrange
        PutShell();
        PutChromium();

        // Act
        var first = PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, new StringWriter(), new StringWriter());
        var second = PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, new StringWriter(), new StringWriter());

        // Assert
        Assert.False(first);
        Assert.False(second);
        Assert.Empty(Calls);
    }

    [Fact]
    public void AFreshHostRunsTheInstallOnceAndTheSecondStartDownloadsNothing()
    {
        // Arrange — nothing on disk.

        // Act
        var first = PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, new StringWriter(), new StringWriter());
        var second = PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, new StringWriter(), new StringWriter());

        // Assert
        Assert.True(first);
        Assert.False(second);
        Assert.Single(Calls);
    }

    [Fact]
    public void AFailedInstall_IsReportedOnTheErrorStream_AndDoesNotThrow()
    {
        // Arrange
        PutShell();
        var error = new StringWriter();

        // Act
        var ran = PlaywrightBrowsers.EnsureInstalled(_root, _ => 7, new StringWriter(), error);

        // Assert
        Assert.True(ran);
        Assert.Contains("exit code 7", error.ToString());
        Assert.Contains("CHROME", error.ToString());
    }

    [Fact]
    public void AnInstallerThatThrows_IsReportedOnTheErrorStream_AndDoesNotThrow()
    {
        // Arrange
        var error = new StringWriter();

        // Act
        var ran = PlaywrightBrowsers.EnsureInstalled(_root, _ => throw new InvalidOperationException("no network"), new StringWriter(), error);

        // Assert
        Assert.True(ran);
        Assert.Contains("no network", error.ToString());
    }

    [Fact]
    public void TheInstallMessageNamesWhichBuildIsMissing()
    {
        // Arrange
        PutShell();
        var output = new StringWriter();

        // Act
        PlaywrightBrowsers.EnsureInstalled(_root, InstallBoth, output, new StringWriter());

        // Assert
        Assert.Contains("full chromium", output.ToString());
        Assert.DoesNotContain("headless shell", output.ToString().Split('\n')[0]);
    }
}
