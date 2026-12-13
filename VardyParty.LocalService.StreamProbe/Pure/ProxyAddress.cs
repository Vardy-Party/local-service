namespace VardyParty.LocalService.StreamProbe;

/// <summary>A plain <c>http://host:port</c> proxy: explicit port, no user info, no path. Pure, so it is unit-tested.</summary>
public sealed record ProxyAddress(string Host, int Port)
{
    /// <summary>The URL form handed to Chrome, ffmpeg and the V1 scrape. IPv6 literals stay bracketed.</summary>
    public string Url => $"http://{HostForUrl}:{Port}";

    /// <summary>The host as it is written in a URL or a CONNECT request line.</summary>
    public string HostForUrl => Host.Contains(':') ? $"[{Host}]" : Host;

    public static bool TryParse(string? text, out ProxyAddress? address, out string? error)
    {
        address = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text) ||
            !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            error = "--proxy must look like http://host:port";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "--proxy must not carry user info (a user name or password in the URL)";
            return false;
        }

        // Uri drops a default port from Authority, so the explicit port is read from the text itself.
        var authority = text.Trim()[(Uri.UriSchemeHttp.Length + 3)..].TrimEnd('/');
        var portText = authority.StartsWith('[')
            ? authority[(authority.LastIndexOf(']') + 1)..].TrimStart(':')
            : authority.Contains(':') ? authority[(authority.LastIndexOf(':') + 1)..] : "";
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535 ||
            (uri.PathAndQuery != "/" && !string.IsNullOrEmpty(uri.PathAndQuery)) || string.IsNullOrEmpty(uri.Host))
        {
            error = "--proxy must look like http://host:port (explicit port 1-65535, no path)";
            return false;
        }

        address = new ProxyAddress(uri.Host.Trim('[', ']'), port);
        return true;
    }
}
