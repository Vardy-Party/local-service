namespace VardyParty.LocalService;

/// <summary>
/// The two plugin calls /play and /v2 make after a verified egress, behind a seam so a test can make them throw through the REAL host
/// (local-service #55). The default reflects into the loaded plugin assemblies through <see cref="StrategyPlugins"/>.
/// </summary>
internal interface IPluginHost
{
    object? Find(IServiceProvider services, string operation);

    IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy);
}

internal sealed class ReflectionPluginHost : IPluginHost
{
    public object? Find(IServiceProvider services, string operation) => StrategyPlugins.Find(services, operation);

    public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy) =>
        StrategyPlugins.Begin(services, operation, dnsOverHttps, proxy);
}
