using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// How <c>POST /mp</c> finishes after an exception. Once NDJSON has started,
/// the body must stay NDJSON.
/// </summary>
internal static class V2StreamResponse
{
    public const string ExecutionFailed = "mp play execution failed";

    public const int MaxCorrelationIdLength = 64;

    /// <summary>
    /// The id echoed in failure bodies and host log lines. A client-supplied <c>X-Correlation-Id</c> is kept only
    /// when it is short and made of <c>[A-Za-z0-9._:-]</c> (other characters are dropped, the rest is cut at
    /// <see cref="MaxCorrelationIdLength"/>); a missing or unusable one is replaced by a generated id.
    /// </summary>
    public static string NormalizeCorrelationId(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var kept = new System.Text.StringBuilder(Math.Min(raw.Length, MaxCorrelationIdLength));
            foreach (var c in raw)
            {
                if (kept.Length == MaxCorrelationIdLength)
                {
                    break;
                }

                if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or ':' or '-')
                {
                    kept.Append(c);
                }
            }

            if (kept.Length > 0)
            {
                return kept.ToString();
            }
        }

        return Guid.NewGuid().ToString("N")[..12];
    }

    /// <summary>
    /// Body of a failed relay call. <paramref name="correlationId"/> matches the host log line (Windows
    /// Application event log or journald, provider/identifier VardyParty.LocalService).
    /// </summary>
    public static string FailureJson(string correlationId) =>
        JsonSerializer.Serialize(new { error = ExecutionFailed, correlationId });

    public static async Task<IResult> CompleteFailureAsync(
        HttpContext http,
        bool wrote,
        JsonSerializerOptions jsonOptions,
        CancellationToken cancellationToken,
        string correlationId)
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
