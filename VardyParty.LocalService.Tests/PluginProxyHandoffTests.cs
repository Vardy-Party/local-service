using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 27: the fail-closed tests showed the gate refusing or passing a request, but nothing asserted what the plugin is HANDED. A
/// stand-in <see cref="IPluginHost"/> on one host instance records it: a VPN-wanting request with a ready exit hands the plugin that
/// exit's proxy (never null), without a profile the plugin is never invoked, and <c>X-Vardy-Vpn: 0</c> hands it no proxy.
/// Not pinned: what a real plugin does with the proxy (the plugin assemblies are not in this repo's test bin).
/// </summary>
public sealed class PluginProxyHandoffTests
{
    private const string PlayPath = "/play/https%3A%2F%2Fexample.test%2Fpage";

    private sealed class RecordingPlugins : IPluginHost
    {
        private readonly List<string> _calls = [];
        private readonly List<string?> _proxies = [];

        public IReadOnlyList<string> Calls { get { lock (_calls) return [.. _calls]; } }

        /// <summary>The proxy argument of every call that takes one, in order.</summary>
        public IReadOnlyList<string?> Proxies { get { lock (_calls) return [.. _proxies]; } }

        private readonly List<bool> _phonePaths = [];

        /// <summary>Whether each <c>Begin</c> asked for the paired phone's longer waits.</summary>
        public IReadOnlyList<bool> PhonePaths { get { lock (_calls) return [.. _phonePaths]; } }

        private void Record(string call)
        {
            lock (_calls) _calls.Add(call);
        }

        private void Record(string call, string? proxy)
        {
            lock (_calls)
            {
                _calls.Add(call);
                _proxies.Add(proxy);
            }
        }

        public object? Find(IServiceProvider services, string operation)
        {
            Record("Find " + operation);
            return new object();
        }

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath)
        {
            Record("Begin " + operation, proxy);
            lock (_calls) _phonePaths.Add(phonePath);
            return new MemoryStream();
        }

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken)
        {
            Record("Resolve " + operation, proxy);
            return Task.FromResult<object>(new { StatusCode = 200, Url = "https://cdn.example.test/live.m3u8", Error = (string?)null });
        }

        public async IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Record("Stream " + operation);
            await Task.CompletedTask;
            yield break;
        }
    }

    private static HttpRequestMessage Request(string path, string connection, string vpnHeader)
    {
        var request = new HttpRequestMessage(path == "/v2" ? HttpMethod.Post : HttpMethod.Get, path)
        {
            Content = path == "/v2" ? JsonContent.Create(new { pageUrl = "https://example.test/page" }) : null
        };
        request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", vpnHeader);
        return request;
    }

    // Unit
    [Fact]
    public async Task TheDefaultPluginHost_WithNoPluginLoaded_FindsNothing_AndRefusesToResolve()
    {
        // Arrange
        IPluginHost host = new ReflectionPluginHost();
        using var services = new ServiceCollection().BuildServiceProvider();

        // Act
        var found = host.Find(services, "play");
        var resolve = () => host.ResolveAsync(services, "play", "https://example.test/page", null, null, null, null, CancellationToken.None);

        // Assert
        Assert.Null(found);
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(resolve);
        Assert.Equal("play plugin not registered", thrown.Message);
    }

    // Business rules, end to end through the real host
    [Theory]
    [InlineData(PlayPath, "Resolve play")]
    [InlineData("/v2", "Begin v2")]
    public async Task VpnWanted_WithAReadyExit_HandsThePluginTheExitProxy(string path, string handoff)
    {
        // Arrange
        var connection = "viewer-handoff-" + Guid.NewGuid().ToString("N");
        var probe = new RouteGuardTests.VerifiedProbe();
        var plugins = new RecordingPlugins();
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, probe, plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = Request(path, connection, "1");

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        await response.Content.ReadAsStringAsync();

        // Assert — the proxy the egress check went through is the one the plugin got
        Assert.Contains(handoff, plugins.Calls);
        var proxy = Assert.Single(plugins.Proxies);
        Assert.NotNull(proxy);
        Assert.Equal(probe.ProxyUrl, new Uri(proxy));
    }

    // Local-service #109: a page the VPN exit cannot load held the one-resolve gate for the paired phone's minutes-long waits.
    [Fact]
    public async Task VpnWanted_WithAReadyExit_DoesNotGiveThePageThePairedPhonesWaits()
    {
        // Arrange
        var connection = "viewer-waits-" + Guid.NewGuid().ToString("N");
        var plugins = new RecordingPlugins();
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = Request("/v2", connection, "1");

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        await response.Content.ReadAsStringAsync();

        // Assert
        Assert.NotNull(Assert.Single(plugins.Proxies));
        Assert.False(Assert.Single(plugins.PhonePaths));
    }

    [Fact]
    public async Task RelayedForAPairedPhone_GivesThePageThePairedPhonesWaits()
    {
        // Arrange
        var plugins = new RecordingPlugins();
        await using var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter>(new FromLoopback());
            services.RemoveAll<IPluginHost>();
            services.AddSingleton<IPluginHost>(plugins);
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            services.RemoveAll<ILoggerProvider>();
            services.AddSingleton<ILoggerProvider>(new ListLoggerProvider());
        }));
        using var client = factory.CreateClient();
        using var request = Request("/v2", "viewer-relayed-" + Guid.NewGuid().ToString("N"), "0");
        request.Headers.TryAddWithoutValidation(PopProxyHeader.Name, "http://127.0.0.1:1");

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        await response.Content.ReadAsStringAsync();

        // Assert
        Assert.Equal("http://127.0.0.1:1", Assert.Single(plugins.Proxies)?.TrimEnd('/'));
        Assert.True(Assert.Single(plugins.PhonePaths));
    }

    /// <summary>The test server has no remote address; the relay header is only accepted from loopback.</summary>
    private sealed class FromLoopback : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, rest) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                return rest(context);
            });
            next(app);
        };
    }

    [Theory]
    [InlineData(PlayPath, "Resolve play")]
    [InlineData("/v2", "Begin v2")]
    public async Task VpnDeclined_HandsThePluginNoProxy_EvenWithAReadyExit(string path, string handoff)
    {
        // Arrange
        var connection = "viewer-direct-" + Guid.NewGuid().ToString("N");
        var plugins = new RecordingPlugins();
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(connection, new RouteGuardTests.VerifiedProbe(), plugins);
        await using var _ = factory;
        using var __ = socket;
        using var request = Request(path, connection, "0");

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));
        await response.Content.ReadAsStringAsync();

        // Assert
        Assert.Contains(handoff, plugins.Calls);
        Assert.Null(Assert.Single(plugins.Proxies));
    }

    [Theory]
    [InlineData(PlayPath)]
    [InlineData("/v2")]
    public async Task VpnWanted_WithNoProfile_IsRefused_AndThePluginIsNeverInvoked(string path)
    {
        // Arrange — the same host, with no profile imported and no tunnel
        var plugins = new RecordingPlugins();
        await using var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginHost>();
            services.AddSingleton<IPluginHost>(plugins);
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            services.RemoveAll<ILoggerProvider>();
            services.AddSingleton<ILoggerProvider>(new ListLoggerProvider());
        }));
        using var client = factory.CreateClient();
        using var request = Request(path, "viewer-noprofile-" + Guid.NewGuid().ToString("N"), "1");

        // Act
        using var response = await client.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(plugins.Calls);
    }
}
