using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VardyParty.LocalService.Compute;
using VardyParty.LocalService.ScrapeHealth;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// local-service #99: every <c>/v2</c> request ends within a documented limit, queueing included, with an answer that is
/// not "no streams found"; a caller that asks gets progress lines while it waits.
/// </summary>
public sealed class V2TimeLimitTests
{
    private const string Playlist = "https://cdn.example.test/live.m3u8";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    // End to end: the limit

    [Fact]
    public async Task WhenThePageNeverFinishes_TheRequestEndsWith504AndATimeLimitLine()
    {
        // Arrange
        using var host = new V2Host(Hang, limit: TimeSpan.FromMilliseconds(300));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        var line = Assert.Single(lines);
        Assert.Equal("error", line.GetProperty("type").GetString());
        Assert.Equal(504, line.GetProperty("statusCode").GetInt32());
        Assert.Equal("time-limit", line.GetProperty("reason").GetString());
        Assert.Equal(V2RequestLimit.ResolvingError, line.GetProperty("error").GetString());
        Assert.Equal("failed", report.GetProperty("status").GetString());
        Assert.Equal(504, report.GetProperty("httpStatus").GetInt32());
        Assert.Equal("v2 time limit reached", report.GetProperty("error").GetString());
        await host.GateFreeAsync();
    }

    [Fact]
    public async Task WhenTheRequestNeverLeavesTheQueue_ItEndsWithTheQueuedError_AndThePageIsNotReported()
    {
        // Arrange
        using var host = new V2Host(Hang, limit: TimeSpan.FromMilliseconds(300));
        var holder = await V2ChromeWaitGate.EnterResolveAsync(host.Gate, CancellationToken.None);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var line = Assert.Single(await LinesAsync(response));
        var reported = await host.Reports.AnyWithinAsync(TimeSpan.FromMilliseconds(500));
        var countWhileHeld = host.Gate.CurrentCount;
        holder.Dispose();

        // Assert
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(V2RequestLimit.QueuedError, line.GetProperty("error").GetString());
        Assert.False(reported);
        Assert.Equal(0, host.Streams);
        Assert.Equal(0, countWhileHeld);
        Assert.Equal(1, host.Gate.CurrentCount);
    }

    [Fact]
    public async Task WhenAStreamWasSentBeforeTheLimit_TheCallerKeepsIt_AndTheReportStaysOk()
    {
        // Arrange
        using var host = new V2Host(ChipThenHang, limit: TimeSpan.FromSeconds(1));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["chip", "error"], lines.Select(Type));
        Assert.Equal(504, lines[1].GetProperty("statusCode").GetInt32());
        Assert.Equal("ok", report.GetProperty("status").GetString());
        Assert.Equal(200, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task WhenThePluginIgnoresCancellation_TheRequestStillEnds_AndTheNextOneWaitsForIt()
    {
        // Arrange
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(_ => Deaf(finish.Task), limit: TimeSpan.FromMilliseconds(300));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var countWhileStillRunning = host.Gate.CurrentCount;
        using var second = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var secondLine = Assert.Single(await LinesAsync(second));
        finish.SetResult();
        await host.GateFreeAsync();

        // Assert
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(0, countWhileStillRunning);
        Assert.Equal(V2RequestLimit.QueuedError, secondLine.GetProperty("error").GetString());
        Assert.Equal(1, host.Streams);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheCallerCancels_TheGateIsFree(bool queued)
    {
        // Arrange
        using var host = new V2Host(Hang, limit: TimeSpan.FromMinutes(5), progressInterval: TimeSpan.FromMilliseconds(20));
        var holder = queued ? await V2ChromeWaitGate.EnterResolveAsync(host.Gate, CancellationToken.None) : null;
        using var cancel = new CancellationTokenSource();
        var request = host.Client.SendAsync(Request(progress: true), HttpCompletionOption.ResponseHeadersRead, cancel.Token);
        using var response = await request.WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await ReadLineAsync(reader);

        // Act
        await cancel.CancelAsync();
        response.Dispose();
        holder?.Dispose();

        // Assert
        await host.GateFreeAsync();
        Assert.Equal(1, host.Gate.CurrentCount);
    }

    // Business rules: which limit

    [Theory]
    [InlineData(false, "error")]
    [InlineData(true, "chip")]
    public async Task OnlyARequestRelayedForAPairedPhoneGetsTheLongerLimit(bool relayed, string expected)
    {
        // Arrange
        using var host = new V2Host(SlowChip, limit: TimeSpan.FromMilliseconds(200), relayedLimit: TimeSpan.FromMinutes(5));
        using var request = Request();
        if (relayed)
        {
            request.Headers.TryAddWithoutValidation(PopProxyHeader.Name, "http://127.0.0.1:1");
        }

        // Act
        using var response = await host.Client.SendAsync(request).WaitAsync(Patience);
        var lines = await LinesAsync(response);

        // Assert
        Assert.Equal(expected, Type(lines[0]));
    }

    [Fact]
    public void TheShippedLimitsFitTheWaitsTheCallersHave()
    {
        // Arrange
        var clientHarvestTimeout = TimeSpan.FromSeconds(330);
        var eightChips = PhonePathBudget.HarvestSequence(8);

        // Act
        var settings = new V2RequestSettings();

        // Assert
        Assert.True(settings.DirectLimit + settings.UnwindGrace < clientHarvestTimeout);
        Assert.True(settings.RelayedLimit > eightChips);
        Assert.True(settings.RelayedLimit + settings.UnwindGrace < PhonePathBudget.HostHttpTimeout);
        Assert.Same(V2ChromeWaitGate.OneResolve, settings.Gate);
    }

    // End to end: progress lines

    [Fact]
    public async Task ACallerThatDoesNotAsk_GetsNoProgressLines()
    {
        // Arrange
        using var host = new V2Host(SlowChip, limit: TimeSpan.FromMinutes(5), progressInterval: TimeSpan.FromMilliseconds(20));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);

        // Assert
        Assert.Equal(["chip", "done"], lines.Select(Type));
    }

    [Fact]
    public async Task ACallerThatAsks_IsToldTheRequestIsQueuedThenResolving()
    {
        // Arrange
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(ct => Gated(finish.Task, ct), limit: TimeSpan.FromMinutes(5), progressInterval: TimeSpan.FromMilliseconds(20));
        var holder = await V2ChromeWaitGate.EnterResolveAsync(host.Gate, CancellationToken.None);
        using var response = await host.Client.SendAsync(Request(progress: true), HttpCompletionOption.ResponseHeadersRead).WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        // Act
        var queued = await ReadLineAsync(reader);
        holder.Dispose();
        var resolving = await ReadUntilAsync(reader, line => Type(line) != "progress" || line.GetProperty("phase").GetString() == "resolving");
        finish.SetResult();
        var chip = await ReadUntilAsync(reader, line => Type(line) != "progress");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("progress", Type(queued));
        Assert.Equal("queued", queued.GetProperty("phase").GetString());
        Assert.Equal("resolving", resolving.GetProperty("phase").GetString());
        Assert.Equal("chip", Type(chip));
    }

    [Theory]
    [InlineData("error", 404)]
    [InlineData("nothing", 404)]
    [InlineData("throw", 500)]
    public async Task AFailureAfterAProgressLine_IsReportedInTheStream(string ending, int expected)
    {
        // Arrange
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(ct => Ending(ending, finish.Task, ct), limit: TimeSpan.FromMinutes(5), progressInterval: TimeSpan.FromMilliseconds(20));
        using var response = await host.Client.SendAsync(Request(progress: true), HttpCompletionOption.ResponseHeadersRead).WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await ReadLineAsync(reader);

        // Act
        finish.SetResult();
        var error = await ReadUntilAsync(reader, line => Type(line) != "progress");
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("error", Type(error));
        Assert.Equal(expected, error.GetProperty("statusCode").GetInt32());
        Assert.Equal(expected, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task TheLimitAfterAProgressLine_IsAnErrorLine()
    {
        // Arrange
        using var host = new V2Host(Hang, limit: TimeSpan.FromSeconds(1), progressInterval: TimeSpan.FromMilliseconds(20));
        using var response = await host.Client.SendAsync(Request(progress: true), HttpCompletionOption.ResponseHeadersRead).WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        // Act
        var error = await ReadUntilAsync(reader, line => Type(line) != "progress");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("time-limit", error.GetProperty("reason").GetString());
    }

    // Unit

    [Theory]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("", false)]
    public void ProgressIsOptIn(string header, bool expected)
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Headers[V2RequestLimit.ProgressHeader] = header;

        // Act
        var wants = V2RequestLimit.WantsProgress(context.Request);

        // Assert
        Assert.Equal(expected, wants);
    }

    [Fact]
    public async Task AWaitThatOutlastsItsToken_HandsTheWorkToAbandonAndThrows()
    {
        // Arrange
        var work = new TaskCompletionSource<bool>();
        Task? abandoned = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        // Act
        var wait = V2RequestLimit.AwaitAsync(
            work.Task, null, () => Task.CompletedTask, TimeSpan.FromMilliseconds(50), t => abandoned = t, limit.Token);

        // Assert
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(Patience));
        Assert.Same(work.Task, abandoned);
    }

    [Fact]
    public async Task ALeaseHeldForUnfinishedWork_ReleasesOnlyWhenTheWorkEnds()
    {
        // Arrange
        using var gate = new SemaphoreSlim(1, 1);
        var lease = (IResolveLease)await V2ChromeWaitGate.EnterResolveAsync(gate, CancellationToken.None);
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lease.HoldUntil(work.Task);

        // Act
        lease.Dispose();
        var countWhileWorking = gate.CurrentCount;
        work.SetResult();
        var released = await gate.WaitAsync(Patience);

        // Assert
        Assert.Equal(0, countWhileWorking);
        Assert.True(released);
    }

    // Fictional plugin streams

    private static async IAsyncEnumerable<object> Hang([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        yield break;
    }

    private static async IAsyncEnumerable<object> ChipThenHang([EnumeratorCancellation] CancellationToken ct)
    {
        yield return new FakeEvent("chip", Url: Playlist);
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    private static async IAsyncEnumerable<object> SlowChip([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(600), ct);
        yield return new FakeEvent("chip", Url: Playlist);
        yield return new FakeEvent("done");
    }

    private static async IAsyncEnumerable<object> Gated(Task finish, [EnumeratorCancellation] CancellationToken ct)
    {
        await finish.WaitAsync(ct);
        yield return new FakeEvent("chip", Url: Playlist);
    }

    private static async IAsyncEnumerable<object> Deaf(Task finish)
    {
        await finish;
        yield break;
    }

    private static async IAsyncEnumerable<object> Ending(string ending, Task finish, [EnumeratorCancellation] CancellationToken ct)
    {
        await finish.WaitAsync(ct);
        if (ending == "throw")
        {
            throw new InvalidOperationException("fictional plugin failure");
        }

        if (ending == "error")
        {
            yield return new FakeEvent("error", 404, "no chips");
        }
    }

    // Helpers

    private static string? Type(JsonElement line) => line.GetProperty("type").GetString();

    private static JsonElement Parse(string line)
    {
        using var document = JsonDocument.Parse(line);
        return document.RootElement.Clone();
    }

    private static async Task<List<JsonElement>> LinesAsync(HttpResponseMessage response) =>
        (await response.Content.ReadAsStringAsync().WaitAsync(Patience))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(Parse)
            .ToList();

    private static async Task<JsonElement> ReadLineAsync(StreamReader reader) =>
        Parse(await reader.ReadLineAsync().WaitAsync(Patience) ?? throw new InvalidOperationException("the stream ended"));

    private static async Task<JsonElement> ReadUntilAsync(StreamReader reader, Func<JsonElement, bool> wanted)
    {
        while (true)
        {
            var line = await ReadLineAsync(reader);
            if (wanted(line))
            {
                return line;
            }
        }
    }

    private static HttpRequestMessage Request(bool progress = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v2") { Content = JsonContent.Create(new { pageUrl = "https://pages.example.test/match" }) };
        request.Headers.TryAddWithoutValidation("X-Vardy-Vpn", "0");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer fictional-token");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.ApiBaseUrl, "https://api.example.test");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.League, "League Alpha");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Home, "Home United");
        request.Headers.TryAddWithoutValidation(ScrapeHealthHeaders.Away, "Away City");
        if (progress)
        {
            request.Headers.TryAddWithoutValidation(V2RequestLimit.ProgressHeader, "1");
        }

        return request;
    }

    private sealed record FakeEvent(string Type, int? StatusCode = null, string? Error = null, string? Url = null);

    private sealed class V2Host : IDisposable
    {
        private readonly LocalServiceWebApplicationFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;
        private readonly ScriptedPlugins _plugins;

        public V2Host(
            Func<CancellationToken, IAsyncEnumerable<object>> stream,
            TimeSpan limit,
            TimeSpan? relayedLimit = null,
            TimeSpan? progressInterval = null)
        {
            _plugins = new ScriptedPlugins(stream);
            var settings = new V2RequestSettings
            {
                DirectLimit = limit,
                RelayedLimit = relayedLimit ?? limit,
                ProgressInterval = progressInterval ?? TimeSpan.FromMinutes(5),
                UnwindGrace = TimeSpan.FromMilliseconds(100),
                Gate = Gate,
            };
            _factory = _root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPluginHost>();
                services.AddSingleton<IPluginHost>(_plugins);
                services.RemoveAll<V2RequestSettings>();
                services.AddSingleton(settings);
                services.AddSingleton<IStartupFilter>(new FromLoopback());
                var readiness = new BrowserReadiness();
                readiness.Set(BrowserState.Ready);
                services.RemoveAll<BrowserReadiness>();
                services.AddSingleton(readiness);
                services.AddHttpClient<ScrapeHealthReporter>().ConfigurePrimaryHttpMessageHandler(() => Reports);
            }));
            Client = _factory.CreateClient();
        }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public CapturedReports Reports { get; } = new();

        public HttpClient Client { get; }

        public int Streams => _plugins.Streams;

        /// <summary>Waits until the permit is back, and leaves it there.</summary>
        public async Task GateFreeAsync()
        {
            Assert.True(await Gate.WaitAsync(Patience), "the gate was not released");
            Gate.Release();
        }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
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

    private sealed class ScriptedPlugins(Func<CancellationToken, IAsyncEnumerable<object>> stream) : IPluginHost
    {
        private int _streams;

        public int Streams => Volatile.Read(ref _streams);

        public object? Find(IServiceProvider services, string operation) => new object();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy) => new MemoryStream();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) => throw new InvalidOperationException("v2 streams; it does not resolve");

        public IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream1, bool listOnly, bool streamResults,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _streams);
            return stream(cancellationToken);
        }
    }

    /// <summary>Stands where the API would: keeps what the reporter posts.</summary>
    private sealed class CapturedReports : HttpMessageHandler
    {
        private readonly Channel<string> _posted = Channel.CreateUnbounded<string>();

        public async Task<JsonElement> ReadAsync()
        {
            using var limit = new CancellationTokenSource(Patience);
            return Parse(await _posted.Reader.ReadAsync(limit.Token));
        }

        public async Task<bool> AnyWithinAsync(TimeSpan wait)
        {
            await Task.Delay(wait);
            return _posted.Reader.TryRead(out _);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _posted.Writer.TryWrite(request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
