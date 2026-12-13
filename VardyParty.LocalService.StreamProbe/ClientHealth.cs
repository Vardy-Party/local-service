using System.Net;
using VardyParty.LocalService.V1.Scrape;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>
/// Playlist and segment health check: fetches the playlist with the scrape's request headers (and the rewritten
/// segment URLs for V2), dialing through the proxy when there is one, and reports whether video bytes arrived.
/// Uses the plugin package's HlsVideoDataProbe, so the probe needs no Client source.
/// </summary>
internal sealed class ClientHealth : IDisposable
{
    public const string Healthy = "Healthy";
    public const string Unhealthy = "Unhealthy";

    private readonly HttpClient _http;

    public ClientHealth(string? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.All
        };
        if (proxy is not null)
        {
            // Options and the tunnel only ever hand over a validated http://host:port (CONNECT proxy).
            handler.Proxy = new WebProxy(proxy);
            handler.UseProxy = true;
        }

        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    public async Task<string> CheckAsync(
        string url,
        Dictionary<string, string>? headers,
        List<string>? rewrittenSegments = null,
        CancellationToken cancellationToken = default)
    {
        var report = await new HlsVideoDataProbe(_http).ProbeAsync(url, headers, rewrittenSegments);
        return report.HasVideoData ? Healthy : Unhealthy;
    }

    public void Dispose() => _http.Dispose();
}
