namespace VardyParty.LocalService;

/// <summary>
/// The plugin calls /play and /v2 make after a verified egress, behind a seam so a test can stand in for the plugin on ONE host: make it
/// throw (local-service #55) or see which proxy it is handed (local-service #27). The default reflects into the loaded plugin assemblies through <see cref="StrategyPlugins"/>.
/// </summary>
internal interface IPluginHost
{
    object? Find(IServiceProvider services, string operation);

    IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath);

    Task<object> ResolveAsync(
        IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
        CancellationToken cancellationToken);

    IAsyncEnumerable<object> StreamAsync(
        IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
        CancellationToken cancellationToken);
}

internal sealed class ReflectionPluginHost : IPluginHost
{
    public object? Find(IServiceProvider services, string operation) => StrategyPlugins.Find(services, operation);

    public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath) =>
        StrategyPlugins.Begin(services, operation, dnsOverHttps, proxy, phonePath);

    public Task<object> ResolveAsync(
        IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
        CancellationToken cancellationToken) =>
        StrategyPlugins.ResolveAsync(services, operation, targetUrl, stream, dnsOverHttps, proxy, connectionId, cancellationToken);

    public IAsyncEnumerable<object> StreamAsync(
        IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
        CancellationToken cancellationToken) =>
        StrategyPlugins.StreamAsync(services, operation, pageUrl, stream, listOnly, streamResults, cancellationToken);
}
