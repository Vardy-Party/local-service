using Microsoft.AspNetCore.Http;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Fails <c>/play</c> and <c>/v2</c> fast with a retryable 503 while the first-run browser download runs,
/// instead of letting the request hang on a browser that is not there yet.
/// </summary>
public static class BrowserReadinessGate
{
    public const string Error = "browser is still installing on this local-service; retry shortly";

    /// <summary>True for a request that needs a browser while none is ready yet.</summary>
    public static bool Refuses(PathString path, BrowserReadiness readiness) =>
        !readiness.IsReady && NeedsBrowser(path);

    public static bool NeedsBrowser(PathString path)
    {
        var value = path.Value ?? "";
        return IsRoute(value, "/play") || IsRoute(value, "/v2");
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
