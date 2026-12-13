using System.Reflection;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>The plugin packs actually loaded into this process, read from their assemblies.</summary>
internal static class LoadedPlugins
{
    private const string Prefix = "VardyParty.LocalService.";

    public static IReadOnlyList<PluginVersion> Versions() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => a.GetName().Name is { } n
                        && n.StartsWith(Prefix, StringComparison.Ordinal)
                        && !n.StartsWith(Prefix + "StreamProbe", StringComparison.Ordinal))
            .Select(a => new PluginVersion(
                a.GetName().Name![Prefix.Length..],
                a.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                    ?? a.GetName().Version?.ToString() ?? "unknown"))
            .ToList();
}
