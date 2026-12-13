namespace VardyParty.LocalService.StreamProbe;

/// <summary>One page (V1) or chip (V2) outcome, and the one-line <c>RESULT</c> it prints.</summary>
public sealed record ProbeResult(string Host, string? Chip, string Resolve, string Health, string Playback, bool Ok, string? Note = null)
{
    public const string NotRun = "not-run";

    /// <summary>Healthy, and when playback was asked for, it has to actually play.</summary>
    public static bool IsOk(bool healthy, bool playRequested, string playback) =>
        healthy && (!playRequested || playback.StartsWith("PLAYS", StringComparison.Ordinal));

    /// <summary>The host the RESULT line is labelled with; never throws, so a bad page cannot abort the run.</summary>
    public static string HostOf(string page) =>
        Uri.TryCreate(page, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.Host : "(unparseable-page)";

    public string Format()
    {
        var chip = Chip is null ? "" : $" chip={string.Concat(Chip.Where(c => !char.IsWhiteSpace(c)))}";
        var note = string.IsNullOrWhiteSpace(Note) ? "" : $" ({Note.Split('\n')[0].Trim()})";
        return Redactor.Redact($"RESULT {Host}{chip} resolve={Resolve} health={Health} playback={Playback}{note}");
    }

    public static string Summary(IReadOnlyCollection<ProbeResult> results) =>
        $"{results.Count(r => r.Ok)}/{results.Count} ok";

    /// <summary>Non-zero when nothing played (or was healthy, without --play).</summary>
    public static int ExitCode(IReadOnlyCollection<ProbeResult> results) => results.Any(r => r.Ok) ? 0 : 2;
}
