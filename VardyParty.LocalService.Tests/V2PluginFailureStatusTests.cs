using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;
using VardyParty.LocalService.ScrapeHealth;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// A <c>v2</c> plugin that fails with 503 (for example a captcha block) reaches the caller as HTTP 503 and the scrape-health
/// report as <c>httpStatus: 503</c> (local-service #79).
/// </summary>
public sealed class V2PluginFailureStatusTests
{
    private const string PageUrl = "https://pages.example.test/match";
    private const string Reason = "captcha block";

    // Unit

    [Fact]
    public void APluginErrorEvent_CarriesItsStatus()
    {
        // Arrange
        var ev = new FakeEvent("error", 503, Reason);

        // Act
        var type = StrategyPlugins.EventType(ev);
        var status = StrategyPlugins.EventStatus(ev);

        // Assert
        Assert.Equal("error", type);
        Assert.Equal(503, status);
    }

    // Business rules

    [Fact]
    public async Task WhenThePluginIsBlockedWith503_TheCallerGets503AndTheErrorLine()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports);
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request(listOnly: false));

        // Assert
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        var line = Assert.Single((await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        using var ev = JsonDocument.Parse(line);
        Assert.Equal("error", ev.RootElement.GetProperty("type").GetString());
        Assert.Equal(503, ev.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal(Reason, ev.RootElement.GetProperty("error").GetString());
    }

    // End to end

    [Fact]
    public async Task WhenThePluginIsBlockedWith503_TheScrapeHealthReportSaysSo()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports);
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request(listOnly: false));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (path, body) = await reports.Posted.Reader.ReadAsync(limit.Token);

        // Assert
        Assert.EndsWith("/scrape-health", path, StringComparison.Ordinal);
        using var report = JsonDocument.Parse(body);
        Assert.Equal(503, report.RootElement.GetProperty("httpStatus").GetInt32());
        Assert.Equal("failed", report.RootElement.GetProperty("status").GetString());
        Assert.Equal("v2", report.RootElement.GetProperty("strategy").GetString());
        Assert.Equal(PageUrl, report.RootElement.GetProperty("streamUrl").GetString());
    }

    private static HttpRequestMessage Request(bool listOnly)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v2") { Content = JsonContent.Create(new { pageUrl = PageUrl, listOnly }) };
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "0");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer fictional-token");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.ApiBaseUrl, "https://api.example.test");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.League, "League Alpha");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Home, "Home United");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Away, "Away City");
        return request;
    }

    private static WebApplicationFactory<Program> Host(CapturedReports reports) =>
        new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginHost>();
            services.AddSingleton<IPluginHost>(new BlockedPlugins());
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            services.AddHttpClient<ScrapeHealthReporter>().ConfigurePrimaryHttpMessageHandler(() => reports);
        }));

    private sealed record FakeEvent(string Type, int StatusCode, string Error);

    private sealed class BlockedPlugins : IPluginHost
    {
        public object? Find(IServiceProvider services, string operation) => new object();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath) => new MemoryStream();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) => throw new InvalidOperationException("v2 streams; it does not resolve");

        public async IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield return new FakeEvent("error", 503, Reason);
        }
    }

    /// <summary>Stands where the API would: keeps what the reporter posts.</summary>
    private sealed class CapturedReports : HttpMessageHandler
    {
        public Channel<(string Path, string Body)> Posted { get; } = Channel.CreateUnbounded<(string, string)>();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Posted.Writer.TryWrite((request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
