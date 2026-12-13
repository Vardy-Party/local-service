namespace VardyParty.LocalService.StreamProbe;

public enum ProbeMode
{
    None,
    V1,
    V2,
}

/// <summary>Parsed command line. Pure: no I/O, so it is unit-tested.</summary>
public sealed class ProbeOptions
{
    public const int DefaultPlaySeconds = 12;

    public const string Usage =
        "Usage: StreamProbe (--v1 | --v2) <page-url> [<page-url> ...] [--stream <label>]\n" +
        "                   [--proxy <http://host:port>] [--vpn-conf <wg.conf> --wireproxy <wireproxy.exe>]\n" +
        "                   [--play <ffmpeg.exe> [--play-seconds <n>]]\n" +
        "  --v1  page URLs -> V1 scrape -> client health -> optional ffmpeg playback\n" +
        "  --v2  match page -> V2 system Chrome -> every chip (or --stream <label>) -> health -> optional playback";

    public ProbeMode Mode { get; private set; }

    public List<string> Pages { get; } = [];

    public string? Stream { get; private set; }

    public string? Proxy { get; private set; }

    public string? VpnConf { get; private set; }

    public string? Wireproxy { get; private set; }

    public string? Ffmpeg { get; private set; }

    public int PlaySeconds { get; private set; } = DefaultPlaySeconds;

    /// <summary>Set when the arguments are unusable; print it with <see cref="Usage"/> and exit 2.</summary>
    public string? Error { get; private set; }

    public static ProbeOptions Parse(IReadOnlyList<string> args)
    {
        var o = new ProbeOptions();
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--v1":
                case "--v2":
                    var mode = a == "--v1" ? ProbeMode.V1 : ProbeMode.V2;
                    if (o.Mode != ProbeMode.None && o.Mode != mode)
                    {
                        return o.Fail("--v1 and --v2 are mutually exclusive");
                    }

                    o.Mode = mode;
                    break;
                case "--vpn-conf":
                case "--wireproxy":
                case "--play":
                case "--stream":
                case "--proxy":
                case "--play-seconds":
                    if (i + 1 >= args.Count)
                    {
                        return o.Fail($"{a} needs a value");
                    }

                    var value = args[++i].Trim();
                    if (a == "--play-seconds")
                    {
                        if (!int.TryParse(value, out var seconds) || seconds <= 0)
                        {
                            return o.Fail("--play-seconds needs a positive whole number");
                        }

                        o.PlaySeconds = seconds;
                    }
                    else if (a == "--vpn-conf")
                    {
                        o.VpnConf = value;
                    }
                    else if (a == "--wireproxy")
                    {
                        o.Wireproxy = value;
                    }
                    else if (a == "--play")
                    {
                        o.Ffmpeg = value;
                    }
                    else if (a == "--stream")
                    {
                        o.Stream = value;
                    }
                    else
                    {
                        o.Proxy = value;
                    }

                    break;
                default:
                    if (a.StartsWith("--", StringComparison.Ordinal))
                    {
                        return o.Fail($"unknown option {a}");
                    }

                    o.Pages.Add(a.Trim());
                    break;
            }
        }

        if (o.Mode == ProbeMode.None)
        {
            return o.Fail("pick --v1 or --v2");
        }

        if (o.Pages.Count == 0)
        {
            return o.Fail("give at least one page URL");
        }

        foreach (var page in o.Pages)
        {
            if (!Uri.TryCreate(page, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || string.IsNullOrEmpty(uri.Host))
            {
                return o.Fail("page URLs must be absolute http or https URLs");
            }
        }

        if (o.Proxy is not null)
        {
            if (!ProxyAddress.TryParse(o.Proxy, out var address, out var proxyError))
            {
                return o.Fail(proxyError!);
            }

            o.Proxy = address!.Url;
        }

        if (o.VpnConf is not null && o.Proxy is not null)
        {
            return o.Fail("--vpn-conf and --proxy are mutually exclusive (the tunnel supplies the proxy)");
        }

        if (o.VpnConf is not null && o.Wireproxy is null)
        {
            return o.Fail("--vpn-conf needs --wireproxy <wireproxy executable> (the probe does not bundle one)");
        }

        if (o.Wireproxy is not null && o.VpnConf is null)
        {
            return o.Fail("--wireproxy only makes sense with --vpn-conf");
        }

        return o;
    }

    /// <summary>
    /// Checks the files the arguments name (<c>--vpn-conf</c>, <c>--wireproxy</c>, <c>--play</c>), so a typo is a usage
    /// error up front and not an exception half way through a run. The check is injected to keep parsing I/O free.
    /// </summary>
    public string? ValidateFiles(Func<string, bool> fileExists)
    {
        foreach (var (option, path) in new[] { ("--vpn-conf", VpnConf), ("--wireproxy", Wireproxy), ("--play", Ffmpeg) })
        {
            if (path is not null && !fileExists(path))
            {
                return $"{option}: file not found";
            }
        }

        return null;
    }

    private ProbeOptions Fail(string error)
    {
        Error = error;
        return this;
    }
}
