namespace VardyParty.LocalService;

/// <summary>
/// Settings for running LocalService as a conformance host: a real process with real
/// sockets, used by protocol conformance runs (binary-to-binary tests). It listens on the
/// ports it is given, keeps all state under <see cref="DataDirectory"/>, and starts no
/// discovery, firewall rules, service-host integration, browser install or scrape plugins.
/// Off unless <c>Conformance:Enabled=true</c>.
/// </summary>
public sealed record ConformanceHostOptions(int HttpPort, int HttpsPort, string DataDirectory, bool BindAllInterfaces, int DiscoveryPort = 0)
{
    public const string SectionName = "Conformance";

    public static ConformanceHostOptions? FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        if (!section.GetValue("Enabled", false))
        {
            return null;
        }

        var httpPort = section.GetValue("HttpPort", 0);
        var httpsPort = section.GetValue("HttpsPort", 0);
        var dataDirectory = section["DataDirectory"];
        if (httpPort is <= 0 or > 65535 || httpsPort is <= 0 or > 65535 || httpPort == httpsPort)
        {
            throw new InvalidOperationException(
                "Conformance:Enabled needs distinct Conformance:HttpPort and Conformance:HttpsPort (1-65535).");
        }

        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            throw new InvalidOperationException("Conformance:Enabled needs Conformance:DataDirectory.");
        }

        var full = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(full);
        var bind = section["BindAddress"];
        var bindAll = string.Equals(bind, "any", StringComparison.OrdinalIgnoreCase);
        if (!bindAll && !string.IsNullOrEmpty(bind) && !string.Equals(bind, "loopback", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Conformance:BindAddress must be 'loopback' (default) or 'any'.");
        }

        var discoveryPort = section.GetValue("DiscoveryPort", 0);
        if (discoveryPort is < 0 or > 65535)
        {
            throw new InvalidOperationException("Conformance:DiscoveryPort must be 0 (off) or 1-65535.");
        }

        return new ConformanceHostOptions(httpPort, httpsPort, full, bindAll, discoveryPort);
    }
}
