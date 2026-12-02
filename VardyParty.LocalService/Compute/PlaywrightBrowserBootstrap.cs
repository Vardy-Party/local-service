using Microsoft.Extensions.Configuration;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Decides whether the host runs the first-run Playwright Chromium install at startup.
/// Snap installs set <c>Playwright__InstallBrowserOnStartup</c> explicitly; unset keeps the
/// historical behaviour (install when no browser is present).
/// </summary>
internal static class PlaywrightBrowserBootstrap
{
    internal const string InstallOnStartupKey = "Playwright:InstallBrowserOnStartup";

    /// <summary>Config gate. Defaults to <c>true</c> when the key is absent.</summary>
    public static bool IsInstallOnStartupEnabled(IConfiguration configuration) =>
        configuration.GetValue(InstallOnStartupKey, true);

    /// <summary>True when <paramref name="browsersPath"/> is missing or holds no browser directories.</summary>
    public static bool IsBrowserMissing(string browsersPath) =>
        !Directory.Exists(browsersPath) || !Directory.EnumerateDirectories(browsersPath).Any();
}
