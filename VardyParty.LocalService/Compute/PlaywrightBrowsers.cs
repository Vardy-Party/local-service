namespace VardyParty.LocalService.Compute;

/// <summary>
/// Whether the Playwright browsers folder holds the two Chromium builds this host needs: the
/// headless shell (V1, <c>/play</c>) and the full <c>chromium</c> build (V2, <c>POST /v2</c>). A folder that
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

    /// <summary>
    /// Folder name of the full build, <c>chromium-&lt;revision&gt;</c>. The headless shell folder
    /// (<c>chromium_headless_shell-&lt;revision&gt;</c>) never matches. Mirrors Strategies'
    /// <c>PlaywrightChromiumLocator</c>, which V2 uses to find the browser: keep the two in step.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex FullBuildFolder =
        new(@"^chromium-\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // The executables Strategies' PlaywrightChromiumLocator accepts, relative to a chromium-NNNN folder.
    private static readonly string[] FullBuildExecutables =
    [
        Path.Combine("chrome-win64", "chrome.exe"),
        Path.Combine("chrome-win", "chrome.exe"),
        Path.Combine("chrome-linux64", "chrome"),
        Path.Combine("chrome-linux", "chrome"),
        Path.Combine("chrome-mac-arm64", "Google Chrome for Testing.app", "Contents", "MacOS", "Google Chrome for Testing"),
        Path.Combine("chrome-mac-x64", "Google Chrome for Testing.app", "Contents", "MacOS", "Google Chrome for Testing"),
        Path.Combine("chrome-mac", "Chromium.app", "Contents", "MacOS", "Chromium"),
    ];

    /// <summary>
    /// True when a <c>chromium-NNNN</c> folder holds a non-empty browser executable at one of the paths
    /// V2's locator accepts. The headless shell does not count: it cannot run <c>--headless=new</c>.
    /// </summary>
    public static bool HasLaunchableChromium(string browsersPath)
    {
        if (!Directory.Exists(browsersPath))
        {
            return false;
        }

        foreach (var folder in Directory.EnumerateDirectories(browsersPath))
        {
            if (!FullBuildFolder.IsMatch(Path.GetFileName(folder)))
            {
                continue;
            }

            if (FullBuildExecutables.Any(relative =>
                {
                    var candidate = Path.Combine(folder, relative);
                    return File.Exists(candidate) && new FileInfo(candidate).Length > 0;
                }))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when either build is missing, so the startup install should run.</summary>
    public static bool NeedsInstall(string browsersPath) =>
        !HasLaunchableHeadlessShell(browsersPath) || !HasLaunchableChromium(browsersPath);

    /// <summary>
    /// Runs <paramref name="install"/> (Playwright's <c>install chromium</c>, which fetches the full build and
    /// the headless shell side by side) when either build is missing, and does nothing when both are present.
    /// A failed install is reported on <paramref name="error"/> and never thrown, so startup continues.
    /// </summary>
    /// <returns>True when the installer ran.</returns>
    public static bool EnsureInstalled(string browsersPath, Func<string[], int> install, TextWriter output, TextWriter error)
    {
        if (!NeedsInstall(browsersPath))
        {
            return false;
        }

        var shell = HasLaunchableHeadlessShell(browsersPath);
        var chromium = HasLaunchableChromium(browsersPath);
        var missing = string.Join(" and ", new[] { shell ? null : "headless shell", chromium ? null : "full chromium" }.Where(m => m is not null));
        output.WriteLine($"Playwright browsers not usable at '{browsersPath}' (missing or incomplete: {missing}) — running install (requires internet access)...");

        const string Failure = "/play and /v2 requests may fail until browsers are installed (offline hosts: run 'playwright install chromium' or set CHROME).";
        try
        {
            Directory.CreateDirectory(browsersPath);
            var exitCode = install(["install", "chromium"]);
            if (exitCode != 0)
            {
                error.WriteLine($"Playwright Chromium install failed with exit code {exitCode}. Service discovery will continue, but {Failure}");
            }
            else
            {
                output.WriteLine("Playwright Chromium installed.");
            }
        }
        catch (Exception ex)
        {
            error.WriteLine($"Playwright Chromium install failed: {ex.Message}. Service discovery will continue, but {Failure}");
        }

        return true;
    }
}
