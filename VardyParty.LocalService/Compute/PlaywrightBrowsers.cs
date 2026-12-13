namespace VardyParty.LocalService.Compute;

/// <summary>
/// Whether the Playwright browsers folder holds a launchable headless shell. A folder that
/// merely has subdirectories is not enough: a copy that kept only the manifests (a publish
/// that drops <c>*.exe</c>) or an install that stopped half way looks present but cannot
/// launch, and <c>/play</c> then fails for good because nothing re-runs the install.
/// </summary>
public static class PlaywrightBrowsers
{
    /// <summary>
    /// Playwright's on-disk folder prefix for the headless shell (the <c>chromium-headless-shell</c>
    /// entry of its browsers.json, with dashes as underscores). Playwright 1.58 uses this name;
    /// earlier releases used <c>headless_shell</c>. A Microsoft.Playwright bump must revisit it:
    /// <c>PlaywrightBrowsersTests</c> checks it against the pinned package's own manifest.
    /// </summary>
    public const string HeadlessShellFolderPrefix = "chromium_headless_shell-";

    public static bool HasLaunchableHeadlessShell(string browsersPath)
    {
        if (!Directory.Exists(browsersPath))
        {
            return false;
        }

        foreach (var folder in Directory.EnumerateDirectories(browsersPath, HeadlessShellFolderPrefix + "*"))
        {
            // chrome-headless-shell.exe on Windows, chrome-headless-shell elsewhere.
            if (Directory.EnumerateFiles(folder, "chrome-headless-shell*", SearchOption.AllDirectories)
                .Any(f => Path.GetFileNameWithoutExtension(f).Equals("chrome-headless-shell", StringComparison.Ordinal)
                          && new FileInfo(f).Length > 0))
            {
                return true;
            }
        }

        return false;
    }
}
