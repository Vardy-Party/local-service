using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// How <c>POST /mp</c> finishes after an exception. Once NDJSON has started,
/// the body must stay NDJSON.
/// </summary>
internal static class V2StreamResponse
{
    public const string ExecutionFailed = "mp play execution failed";

    /// <summary>
    /// Body of a failed relay call. <paramref name="correlationId"/> matches the host log line
    /// (Windows Application event log, provider VardyParty.LocalService).
    /// </summary>
    public static string FailureJson(string? correlationId) =>
        JsonSerializer.Serialize(new { error = ExecutionFailed, correlationId });

    public static async Task<IResult> CompleteFailureAsync(
        HttpContext http,
        bool wrote,
        JsonSerializerOptions jsonOptions,
        CancellationToken cancellationToken,
        string? correlationId = null)
    {
        if (!wrote)
        {
            return Results.Json(new { error = ExecutionFailed, correlationId },
                statusCode: StatusCodes.Status500InternalServerError);
        }

        try
        {
            await http.Response.WriteAsync(
                    JsonSerializer.Serialize(new { type = "error", statusCode = 500, error = ExecutionFailed, correlationId }, jsonOptions) + "\n",
                    cancellationToken)
                .ConfigureAwait(false);
            await http.Response.Body.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (http.RequestAborted.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            // guest already left
        }

        return Results.Empty;
    }
}
