namespace VardyParty.LocalService.StreamProbe;

/// <summary>Request failures for one host (host name only, never a URL).</summary>
public sealed record HostFailures(string Host, int Failed, int Pending);

/// <summary>One loaded plugin pack: assembly name and its informational version (<c>0.1.24+c74acae</c>).</summary>
public sealed record PluginVersion(string Name, string Version);

/// <summary>
/// What one page (V1) or match page (V2) run did, as a single parsable <c>SUMMARY</c> line printed at the default
/// log level. A <c>null</c> count is something the plugin does not report for this mode and prints as <c>n/a</c>.
/// Only host names are ever printed: never a URL, a query string, a cookie or a header.
/// </summary>
public sealed record RunSummary(
    string Mode,
    string Host,
    int? Frames,
    int? ClicksDone,
    int? ClicksTotal,
    int? RequestsFailed,
    IReadOnlyList<HostFailures> FailedHosts,
    long? PageLoadMs,
    long ElapsedMs,
    bool PlaylistFound,
    string? PlaylistHow,
    IReadOnlyList<PluginVersion> Plugins)
{
    public const string NotAvailable = "n/a";

    /// <summary>Most failing hosts listed before the rest are folded into <c>+N</c>.</summary>
    public const int MaxHosts = 5;

    public string Format()
    {
        var clicked = ClicksTotal is null ? NotAvailable : $"{ClicksDone ?? 0}/{ClicksTotal}";
        var failed = RequestsFailed?.ToString() ?? NotAvailable;
        var load = PageLoadMs is null ? NotAvailable : $"{PageLoadMs}ms";
        var playlist = PlaylistFound ? $"found({Token(PlaylistHow ?? "unknown")})" : "none";
        return $"SUMMARY mode={Mode} host={HostOnly(Host)} frames={Frames?.ToString() ?? NotAvailable} clicked={clicked} " +
               $"filter-failed={failed} failed-hosts={FormatHosts()} pageload={load} elapsed={ElapsedMs}ms " +
               $"playlist={playlist} plugins={FormatPlugins()}";
    }

    private string FormatHosts()
    {
        if (FailedHosts.Count == 0)
        {
            return "none";
        }

        var shown = FailedHosts
            .OrderByDescending(h => h.Failed + h.Pending)
            .ThenBy(h => h.Host, StringComparer.Ordinal)
            .Take(MaxHosts)
            .Select(h => $"{HostOnly(h.Host)}({h.Failed}" + (h.Pending > 0 ? $"+{h.Pending}pending" : "") + ")");
        var more = FailedHosts.Count - MaxHosts;
        return string.Join(",", shown) + (more > 0 ? $",+{more}" : "");
    }

    private string FormatPlugins() =>
        Plugins.Count == 0
            ? "none"
            : string.Join(",", Plugins.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => $"{Token(p.Name)}@{ShortVersion(p.Version)}"));

    /// <summary>The host of a URL, or of a bare host name; scheme, port, path, query and fragment are dropped.</summary>
    public static string HostOnly(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "(unknown)";
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
        {
            return uri.Host;
        }

        var end = value.IndexOfAny(['/', '?', '#', ':', ' ', '@', '=', '&']);
        var host = end < 0 ? value : value[..end];
        return host.Length == 0 ? "(unknown)" : host;
    }

    /// <summary>Informational version with at most 7 characters of build metadata: <c>0.1.24+c74acae003fc</c> becomes <c>0.1.24+c74acae</c>.</summary>
    public static string ShortVersion(string version)
    {
        var plus = version.IndexOf('+');
        return plus < 0 || version.Length - plus - 1 <= 7 ? version : version[..(plus + 8)];
    }

    // Keeps a value on one whitespace-free token and drops anything from a query or fragment marker on so the line stays parsable.
    private static string Token(string value)
    {
        var cut = value.IndexOfAny(['?', '#', '&', ';']);
        return string.Concat((cut < 0 ? value : value[..cut]).Where(c => !char.IsWhiteSpace(c) && c != '='));
    }
}
