namespace VardyParty.LocalService.Compute;

/// <summary>
/// What a <c>/v2</c> NDJSON stream came to, for the scrape-health report. The HTTP status goes out with the first line,
/// so a failure after it is only visible here: an <c>error</c> line (a captcha block after a cleared check), or a stream
/// that ends without any playlist. A failure after a playlist was already sent is not counted: the caller has a stream to play.
/// </summary>
internal sealed class V2StreamOutcome
{
    private const int NoPlaylistStatus = StatusCodes.Status502BadGateway;

    /// <summary>True once a chip with a playlist URL has been seen.</summary>
    public bool SentPlaylist { get; private set; }

    /// <summary>Status of the <c>error</c> line that ended the stream without any playlist, or null.</summary>
    public int? FailureStatus { get; private set; }

    /// <summary>
    /// The status to report once the stream has ended: the <c>error</c> line's, else 502 where the response succeeded but
    /// no playlist was sent, else the response's own.
    /// </summary>
    public int ReportStatus(int responseStatus) =>
        FailureStatus
        ?? (!SentPlaylist && responseStatus is >= 200 and < 300 ? NoPlaylistStatus : responseStatus);

    public void Observe(object ev)
    {
        var type = StrategyPlugins.EventType(ev);
        if (type == "chip" && !string.IsNullOrWhiteSpace(StrategyPlugins.Text(ev, "Url")))
        {
            SentPlaylist = true;
        }
        else if (type == "error" && !SentPlaylist)
        {
            FailureStatus = StrategyPlugins.EventStatus(ev);
        }
    }
}
