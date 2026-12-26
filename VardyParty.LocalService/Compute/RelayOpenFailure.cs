using System.Text.Json;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Why the VPN exit could not open a host. The exit may put a `reason` on its `open-failed` frame:
/// `dns`, `refused`, `timeout` or `no-route`. An older exit sends none. Only these words are turned
/// into log text; anything else the other end sends is never written to the log.
/// </summary>
internal static class RelayOpenFailure
{
    public const string Unrecognised = "reason not recognised";

    /// <summary>The wire word when the frame carries a recognised reason, else null. Only a dial the exit made has one.</summary>
    public static string? DialReason(JsonElement frame) =>
        frame.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
        && reason.GetString() is ("dns" or "refused" or "timeout" or "no-route") and var word
            ? word
            : null;

    /// <summary>The reason in words, or null when the frame carries none.</summary>
    public static string? Describe(JsonElement frame)
    {
        if (!frame.TryGetProperty("reason", out var reason) || reason.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return (reason.ValueKind == JsonValueKind.String ? reason.GetString() : null) switch
        {
            "dns" => "DNS lookup failed",
            "refused" => "connection refused",
            "timeout" => "connect timed out",
            "no-route" => "no route to host",
            _ => Unrecognised
        };
    }
}
