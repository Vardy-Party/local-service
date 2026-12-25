namespace VardyParty.LocalService.Compute;

/// <summary>
/// What a <c>/v2</c> NDJSON stream came to, for the scrape-health report. The HTTP status goes out with the first line,
/// so an <c>error</c> line after it (a captcha block after a cleared check) is only visible here. A failure after a
/// playlist was already sent is not counted: the caller has a stream to play.
/// </summary>
internal sealed class V2StreamOutcome
{
    private bool sentPlaylist;

    /// <summary>Status of the <c>error</c> line that ended the stream without any playlist, or null.</summary>
    public int? FailureStatus { get; private set; }

    public void Observe(object ev)
    {
        var type = StrategyPlugins.EventType(ev);
        if (type == "chip" && !string.IsNullOrWhiteSpace(StrategyPlugins.Text(ev, "Url")))
        {
            sentPlaylist = true;
        }
        else if (type == "error" && !sentPlaylist)
        {
            FailureStatus = StrategyPlugins.EventStatus(ev);
        }
    }
}
