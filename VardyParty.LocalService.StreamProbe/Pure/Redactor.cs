using System.Text.RegularExpressions;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>Everything the probe prints goes through here: query values, cookies, credentials, URL user info, token path segments and WireGuard keys are masked.</summary>
public static partial class Redactor
{
    public const string Mask = "[redacted]";

    [GeneratedRegex(@"/token-[^/?#\s""']*", RegexOptions.IgnoreCase)]
    private static partial Regex TokenSegment();

    // Every query value is masked and only the key is kept, whatever the key is called: a name list
    // (token, sig, access_token, X-Amz-Signature, md5, st, hmac, ...) is never complete.
    [GeneratedRegex(@"(?<k>[?&;][^=&#\s""'<>()\\]*=)[^&#\s""')<>\\]*")]
    private static partial Regex QueryValue();

    // The JSON encoder writes '&' as \u0026, which would hide every parameter after the first.
    [GeneratedRegex(@"\\u0026|&amp;", RegexOptions.IgnoreCase)]
    private static partial Regex EscapedAmpersand();

    // Header lines: the whole value goes, to the end of the line (cookies and credentials carry ';' and ',').
    [GeneratedRegex(@"(?<k>\b(?:Proxy-Authorization|Authorization|Set-Cookie|Cookie|X-[\w-]*(?:Token|Key|Auth|Secret)[\w-]*)[""']?\s*[:=]\s*[""']?)[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex SecretHeader();

    [GeneratedRegex(@"(?<k>\b(?:Bearer|Basic)\s+)[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase)]
    private static partial Regex AuthScheme();

    // scheme://user:password@host : the proxy and any page URL may carry credentials.
    [GeneratedRegex(@"(?<k>://)[^/\s@""'?#]+@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"(?<k>\b(?:PrivateKey|PublicKey|PresharedKey|private_key|public_key|preshared_key)\s*[=:]\s*)\S+", RegexOptions.IgnoreCase)]
    private static partial Regex KeyLine();

    // A WireGuard key is 32 bytes of base64: 43 characters and a trailing '='.
    [GeneratedRegex(@"(?<![A-Za-z0-9+/=])[A-Za-z0-9+/]{43}=(?![A-Za-z0-9+/=])")]
    private static partial Regex WireGuardKey();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? "";
        }

        text = EscapedAmpersand().Replace(text, "&");
        text = SecretHeader().Replace(text, "${k}" + Mask);
        text = AuthScheme().Replace(text, "${k}" + Mask);
        text = UserInfo().Replace(text, "${k}" + Mask + "@");
        text = TokenSegment().Replace(text, "/token-" + Mask);
        text = QueryValue().Replace(text, "${k}" + Mask);
        text = KeyLine().Replace(text, "${k}" + Mask);
        return WireGuardKey().Replace(text, Mask);
    }
    /// <summary>Scheme, host and path only; the query string is where tokens live.</summary>
    public static string Url(string? url) =>
        url is null ? "(none)"
        : Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Redact(uri.GetLeftPart(UriPartial.Path))
        : "(unparseable)";
}
