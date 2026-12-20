using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Fails <c>/play</c> and <c>/v2</c> fast with a retryable 503 while the first-run browser download runs,
/// instead of letting the request hang on a browser that is not there yet. Runs after authentication, so a
/// caller who would get 401/403 still does. <c>/v2</c> is not refused when an explicit Chrome is configured.
/// </summary>
public static class BrowserReadinessGate
{
    public const string Error = "browser is still installing on this local-service; retry shortly";

    /// <summary>True when <c>CHROME</c> or <c>Chrome:ExecutablePath</c> names a browser, so V2 does not need the download.</summary>
    public static bool ExplicitChromeConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Chrome:ExecutablePath"])
        || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CHROME"));

    /// <summary>True for a request that needs the downloaded browser while it is still installing.</summary>
    public static bool Refuses(PathString path, BrowserReadiness readiness, bool explicitChrome) =>
        readiness.IsInstalling && NeedsDownloadedBrowser(path, explicitChrome);

    public static bool NeedsDownloadedBrowser(PathString path, bool explicitChrome)
    {
        var value = path.Value ?? "";
        return IsRoute(value, "/play") || (!explicitChrome && IsRoute(value, "/v2"));
    }

    private static bool IsRoute(string path, string route) =>
        path.Equals(route, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(route + "/", StringComparison.OrdinalIgnoreCase);

    public static async Task WriteRefusalAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.Headers.RetryAfter = BrowserReadiness.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(new { error = Error, retryable = true, browserReady = false });
    }
}
