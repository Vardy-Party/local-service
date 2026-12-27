using System.Net;
using System.Text;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Whether a resolved link's playlist can be read through one server. A resolve that returns a link nobody can open counts for
/// nothing (local-service #94). Only playlists are read, never a segment.
/// </summary>
internal static class VpnPlaylistProbe
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private const int MaxBytes = 1024 * 1024;

    /// <summary>True when the playlist at <paramref name="url"/>, and its first variant if it is a master, is an HLS playlist.</summary>
    public static async Task<bool> IsReadableAsync(
        string url, IReadOnlyDictionary<string, string> headers, string proxyUrl, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        // The proxy is the only way out: a server that cannot be reached through it fails the read rather than going direct.
        using var handler = new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy(proxyUrl) { BypassProxyOnLocal = false },
            AutomaticDecompression = DecompressionMethods.All
        };
        using var http = new HttpClient(handler) { Timeout = Timeout };
        try
        {
            var (text, address) = await ReadAsync(http, uri, headers, cancellationToken).ConfigureAwait(false);
            if (text is null)
            {
                return false;
            }

            if (FirstVariant(text) is not { } variant)
            {
                return true;
            }

            var (media, _) = await ReadAsync(http, new Uri(address, variant), headers, cancellationToken).ConfigureAwait(false);
            return media is not null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UriFormatException
                                       || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>The first variant a master playlist names, or null for a media playlist.</summary>
    internal static string? FirstVariant(string playlist)
    {
        var next = false;
        foreach (var raw in playlist.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal))
            {
                next = true;
            }
            else if (next && line.Length > 0 && !line.StartsWith('#'))
            {
                return line;
            }
        }

        return null;
    }

    private static async Task<(string? Text, Uri Address)> ReadAsync(
        HttpClient http, Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        foreach (var (name, value) in headers)
        {
            if (!name.StartsWith(':') && !name.Equals("host", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase))
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var address = response.RequestMessage?.RequestUri ?? uri;
        if (!response.IsSuccessStatusCode)
        {
            return (null, address);
        }

        // HttpClient's timeout ends at the headers here, so the body gets its own.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Timeout);
        await using var body = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
        var buffer = new byte[MaxBytes];
        var used = 0;
        int read;
        while (used < buffer.Length && (read = await body.ReadAsync(buffer.AsMemory(used), limit.Token).ConfigureAwait(false)) > 0)
        {
            used += read;
        }

        var text = Encoding.UTF8.GetString(buffer, 0, used).TrimStart('\uFEFF');
        return (text.StartsWith("#EXTM3U", StringComparison.Ordinal) ? text : null, address);
    }
}
