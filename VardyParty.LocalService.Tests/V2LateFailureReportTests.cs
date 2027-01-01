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
/// <c>/v2</c> sends its HTTP status with the first line, so a failure that follows an earlier line (a captcha block after
/// a cleared check) leaves HTTP 200. The scrape-health report must still say the resolve failed.
/// </summary>
public sealed class V2LateFailureReportTests
{
    private const string PageUrl = "https://pages.example.test/match";
    private const string Playlist = "https://cdn.example.test/live.m3u8";

    // End to end

    [Fact]
    public async Task WhenACaptchaBlocksAfterAClearedCheck_TheReportIsAFailedCaptchaBlock()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("captcha-cleared"), new FakeEvent("error", 503, "blocked by captcha"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("failed", report.GetProperty("status").GetString());
        Assert.Equal(503, report.GetProperty("httpStatus").GetInt32());
        Assert.Equal("v2", report.GetProperty("strategy").GetString());
        Assert.Equal("v2 stream failed", report.GetProperty("error").GetString());
    }

    // Business rules

    [Fact]
    public async Task WhenNoStreamIsFoundAfterAClearedCheck_TheReportCarriesThatStatus()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("captcha-cleared"), new FakeEvent("error", 404, "no chips"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal("failed", report.GetProperty("status").GetString());
        Assert.Equal(404, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task WhenAPlaylistWasSentBeforeTheFailure_TheReportStaysOk()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("chips"), new FakeEvent("chip", Url: Playlist), new FakeEvent("error", 409, "wiped"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal("ok", report.GetProperty("status").GetString());
        Assert.Equal(200, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task WhenAClearedCheckLeadsToAPlaylist_TheReportIsOk()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("captcha-cleared"), new FakeEvent("chip", Url: Playlist), new FakeEvent("done"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal("ok", report.GetProperty("status").GetString());
        Assert.Equal(200, report.GetProperty("httpStatus").GetInt32());
    }

    // No playlist and no error line (local-service #87)

    [Fact]
    public async Task WhenNoChipGivesAPlaylist_TheReportIsFailedWith502AndTheResponseIsUnchanged()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("chips"), new FakeEvent("chip"), new FakeEvent("chip"), new FakeEvent("done"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(4, lines.Length);
        Assert.DoesNotContain(lines, line => line.Contains("\"error\"", StringComparison.Ordinal));
        Assert.Equal("failed", report.GetProperty("status").GetString());
        Assert.Equal(502, report.GetProperty("httpStatus").GetInt32());
        Assert.Equal("v2 stream failed", report.GetProperty("error").GetString());
    }

    [Fact]
    public async Task WhenOneChipOfSeveralGivesAPlaylist_TheReportIsOk()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports, new FakeEvent("chips"), new FakeEvent("chip"), new FakeEvent("chip", Url: Playlist), new FakeEvent("done"));
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal("ok", report.GetProperty("status").GetString());
        Assert.Equal(200, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task WhenThePluginWritesNothing_TheReportKeepsThe404()
    {
        // Arrange
        var reports = new CapturedReports();
        await using var factory = Host(reports);
        using var client = factory.CreateClient();

        // Act
        using var response = await client.SendAsync(Request());
        var report = await reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("failed", report.GetProperty("status").GetString());
        Assert.Equal(404, report.GetProperty("httpStatus").GetInt32());
    }

    [Theory]
    [InlineData(200, 502)]
    [InlineData(404, 404)]
    public void AStreamWithoutAPlaylistOrAnErrorLine_ReportsAFailure(int responseStatus, int expected)
    {
        // Arrange
        var outcome = new V2StreamOutcome();
        outcome.Observe(new FakeEvent("chip"));
        outcome.Observe(new FakeEvent("done"));

        // Act
        var status = outcome.ReportStatus(responseStatus);

        // Assert
        Assert.Equal(expected, status);
    }

    [Fact]
    public void AStreamWithAPlaylist_ReportsTheResponseStatus()
    {
        // Arrange
        var outcome = new V2StreamOutcome();
        outcome.Observe(new FakeEvent("chip", Url: Playlist));

        // Act
        var status = outcome.ReportStatus(200);

        // Assert
        Assert.Equal(200, status);
    }

    // Unit

    [Fact]
    public void AnErrorEventWithoutAPlaylist_IsTheOutcome()
    {
        // Arrange
        var outcome = new V2StreamOutcome();

        // Act
        outcome.Observe(new FakeEvent("captcha-cleared"));
        outcome.Observe(new FakeEvent("error", 503, "blocked"));

        // Assert
        Assert.Equal(503, outcome.FailureStatus);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AChipWithoutAUrl_DoesNotHideALaterFailure(string? url)
    {
        // Arrange
        var outcome = new V2StreamOutcome();

        // Act
        outcome.Observe(new FakeEvent("chip", Url: url));
        outcome.Observe(new FakeEvent("error", 409, "wiped"));

        // Assert
        Assert.Equal(409, outcome.FailureStatus);
    }

    private static HttpRequestMessage Request()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v2") { Content = JsonContent.Create(new { pageUrl = PageUrl }) };
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "0");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer fictional-token");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.ApiBaseUrl, "https://api.example.test");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.League, "League Alpha");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Home, "Home United");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Away, "Away City");
        return request;
    }

    private static WebApplicationFactory<Program> Host(CapturedReports reports, params FakeEvent[] events) =>
        new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPluginHost>();
            services.AddSingleton<IPluginHost>(new ScriptedPlugins(events));
            var readiness = new BrowserReadiness();
            readiness.Set(BrowserState.Ready);
            services.RemoveAll<BrowserReadiness>();
            services.AddSingleton(readiness);
            services.AddHttpClient<ScrapeHealthReporter>().ConfigurePrimaryHttpMessageHandler(() => reports);
        }));

    private sealed record FakeEvent(string Type, int? StatusCode = null, string? Error = null, string? Url = null);

    private sealed class ScriptedPlugins(FakeEvent[] events) : IPluginHost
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
            foreach (var ev in events)
            {
                yield return ev;
            }
        }
    }

    /// <summary>Stands where the API would: keeps what the reporter posts.</summary>
    private sealed class CapturedReports : HttpMessageHandler
    {
        private readonly Channel<string> _posted = Channel.CreateUnbounded<string>();

        public async Task<JsonElement> ReadAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var document = JsonDocument.Parse(await _posted.Reader.ReadAsync(limit.Token));
            return document.RootElement.Clone();
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _posted.Writer.TryWrite(request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
