using System.Collections;

namespace VardyParty.LocalService.Compute;

/// <summary>A sample that resolved: the playlist and the headers it must be read with.</summary>
public sealed record VpnResolvedStream(string Url, IReadOnlyDictionary<string, string> Headers);

/// <summary>Resolves sample links through one server.</summary>
public interface IVpnSampleResolver : IAsyncDisposable
{
    Task<VpnResolvedStream?> ResolveAsync(VpnExitSample sample, string proxyUrl, CancellationToken cancellationToken);
}

/// <summary>
/// Makes one resolver for each server measured. The scraper remembers where a link's player was, so a resolver shared between
/// servers would let a server skip a page it cannot open itself.
/// </summary>
public interface IVpnSampleResolvers
{
    bool Available(IServiceProvider services);

    IVpnSampleResolver Create(IServiceProvider services);
}

/// <summary>The <c>/play</c> plugin in a service container of its own, with its own browser and cache.</summary>
internal sealed class PluginSampleResolvers(IConfiguration configuration, ILoggerFactory loggers) : IVpnSampleResolvers
{
    public bool Available(IServiceProvider services) => StrategyPlugins.Find(services, "play") is not null;

    public IVpnSampleResolver Create(IServiceProvider services)
    {
        var collection = new ServiceCollection();
        collection.AddSingleton(loggers);
        collection.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        collection.AddSingleton(configuration);
        StrategyPlugins.RegisterOperation(collection, configuration, "play");
        return new Resolver(collection.BuildServiceProvider());
    }

    private sealed class Resolver(ServiceProvider provider) : IVpnSampleResolver
    {
        public async Task<VpnResolvedStream?> ResolveAsync(VpnExitSample sample, string proxyUrl, CancellationToken cancellationToken)
        {
            var result = await StrategyPlugins
                .ResolveAsync(provider, "play", sample.Url, sample.Stream, null, proxyUrl, null, cancellationToken)
                .ConfigureAwait(false);
            var url = StrategyPlugins.Text(result, "Url");
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            var headers = result.GetType().GetProperty("RequestHeaders")?.GetValue(result) as IEnumerable<KeyValuePair<string, string>>;
            return new VpnResolvedStream(url, headers?.ToDictionary(StringComparer.OrdinalIgnoreCase) ?? []);
        }

        public async ValueTask DisposeAsync()
        {
            await StrategyPlugins.DisposeOperationAsync(provider, "play").ConfigureAwait(false);
            await provider.DisposeAsync().ConfigureAwait(false);
        }
    }
}
