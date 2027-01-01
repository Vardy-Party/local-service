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
using Microsoft.Extensions.Logging;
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

    /// <summary>A limit a test runs into: roomy enough for a cold runner to reach the resolve first.</summary>
    private static readonly TimeSpan Reached = TimeSpan.FromSeconds(2);

    // End to end: the limit

    [Fact]
    public async Task WhenThePageNeverFinishes_TheRequestEndsWith504AndATimeLimitLine()
    {
        // Arrange
        using var host = new V2Host(Hang, limit: Reached);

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
        using var host = new V2Host(ChipThenHang, limit: Reached);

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
        using var host = new V2Host(_ => Deaf(finish.Task), limit: Reached);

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
        // The holder keeps the permit until the server has ended the cancelled request, so it cannot win it late.
        await host.RequestEndedAsync();
        holder?.Dispose();

        // Assert
        await host.GateFreeAsync();
        Assert.Equal(1, host.Gate.CurrentCount);
        Assert.Equal(queued ? 0 : 1, host.Streams);
    }

    // End to end: review findings on the gate and on a plugin that ends quietly

    [Fact]
    public async Task WhenAProgressWriteFailsMidResolve_TheGateIsHeldUntilTheResolveEnds()
    {
        // Arrange
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(_ => Deaf(finish.Task), limit: TimeSpan.FromMinutes(5),
            progressInterval: TimeSpan.FromMilliseconds(20), failProgressWrites: true);

        // Act
        using var response = await host.Client.SendAsync(Request(progress: true)).WaitAsync(Patience);
        var countWhileStillRunning = host.Gate.CurrentCount;
        var lines = await LinesAsync(response);
        finish.SetResult();

        // Assert
        Assert.Equal(500, lines[^1].GetProperty("statusCode").GetInt32());
        Assert.Equal(0, countWhileStillRunning);
        await host.GateFreeAsync();
    }

    [Fact]
    public async Task WhenAProgressWriteFails_TheResolveIsCancelled()
    {
        // Arrange
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(ct => Watched(cancelled, ct), limit: TimeSpan.FromMinutes(5),
            progressInterval: TimeSpan.FromMilliseconds(20), failProgressWrites: true);

        // Act
        using var response = await host.Client.SendAsync(Request(progress: true)).WaitAsync(Patience);

        // Assert
        await cancelled.Task.WaitAsync(Patience);
        await host.GateFreeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenThePluginEndsQuietlyAtTheLimit_ItIsStillATimeLimit(bool chipFirst)
    {
        // Arrange
        using var host = new V2Host(ct => Quiet(chipFirst, ct), limit: Reached);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(chipFirst ? HttpStatusCode.OK : HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.Equal(chipFirst ? ["chip", "error"] : ["error"], lines.Select(Type));
        Assert.Equal("time-limit", lines[^1].GetProperty("reason").GetString());
        Assert.Equal(chipFirst ? 200 : 504, report.GetProperty("httpStatus").GetInt32());
    }

    [Fact]
    public async Task WhenCleanupOutlastsTheLimit_TheAnswerDoesNotWaitForIt()
    {
        // Arrange: the limit passes while the first line is being written, so the plugin is suspended at its yield.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(_ => SlowToClose(closed.Task), limit: Reached, stallEventWrites: Reached * 1.5);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var countWhileStillClosing = host.Gate.CurrentCount;
        closed.SetResult();

        // Assert
        Assert.Equal(["chip", "error"], lines.Select(Type));
        Assert.Equal(0, countWhileStillClosing);
        await host.GateFreeAsync();
    }

    [Fact]
    public async Task AResolveThatHadLittleTimeIsNotReportedAsAFailure()
    {
        // Arrange
        using var host = new V2Host(Hang, limit: Reached, minimumTryToReport: TimeSpan.FromMinutes(1));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var reported = await host.Reports.AnyWithinAsync(TimeSpan.FromMilliseconds(500));

        // Assert
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.False(reported);
    }

    [Theory]
    [InlineData(V2Phase.CheckingVpn, V2RequestLimit.CheckingVpnError)]
    [InlineData(V2Phase.Queued, V2RequestLimit.QueuedError)]
    [InlineData(V2Phase.Resolving, V2RequestLimit.ResolvingError)]
    public void TheErrorNamesWhatTheTimeWentOn(object phase, string expected)
    {
        // Arrange
        var at = (V2Phase)phase;

        // Act
        var error = V2RequestLimit.ErrorFor(at);

        // Assert
        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(4, 6)]
    [InlineData(10, 0)]
    [InlineData(25, 0)]
    public void TheNextProgressLineIsTimedFromTheLastLine(int since, int expected)
    {
        // Arrange
        var interval = TimeSpan.FromSeconds(10);

        // Act
        var until = V2RequestLimit.UntilNextLine(interval, TimeSpan.FromSeconds(since));

        // Assert
        Assert.Equal(TimeSpan.FromSeconds(expected), until);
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

    // Business rules: what is a whole answer, and what counts as tried

    [Theory]
    [InlineData("done", false, true)]
    [InlineData("error", false, true)]
    [InlineData("chips", true, true)]
    [InlineData("chips", false, false)]
    [InlineData("chip", false, false)]
    [InlineData("chip", true, false)]
    [InlineData(null, false, false)]
    public void OnlyTheLastLineOfAnAnswerEndsIt(string? type, bool listOnly, bool expected)
    {
        // Arrange
        var line = type;

        // Act
        var last = V2RequestLimit.IsLastLine(line, listOnly);

        // Assert
        Assert.Equal(expected, last);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    public void OnceTheLastLineIsOut_OnlyAStopOutranksTheAnswer(bool written, bool cancelled, bool stopping, bool expected)
    {
        // Arrange
        Exception failure = cancelled ? new OperationCanceledException() : new InvalidOperationException("fictional cleanup failure");

        // Act
        var cleanupOnly = V2RequestLimit.IsCleanupOnly(failure, written, stopping);

        // Assert
        Assert.Equal(expected, cleanupOnly);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(240, true)]
    [InlineData(241, false)]
    [InlineData(299, false)]
    public void AResolveIsTriedUpToTheLimit(int resolvingFromSeconds, bool expected)
    {
        // Arrange
        var settings = new V2RequestSettings();

        // Act
        var tried = V2RequestLimit.TriedLongEnough(
            settings.DirectLimit, TimeSpan.FromSeconds(resolvingFromSeconds), settings.MinimumTryToReport);

        // Assert
        Assert.Equal(expected, tried);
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
        using var host = new V2Host(Hang, limit: Reached, progressInterval: TimeSpan.FromMilliseconds(20));
        using var response = await host.Client.SendAsync(Request(progress: true), HttpCompletionOption.ResponseHeadersRead).WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());

        // Act
        var error = await ReadUntilAsync(reader, line => Type(line) != "progress");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("time-limit", error.GetProperty("reason").GetString());
    }

    // End to end: a stream that had already ended when the limit passed (local-service #101)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AListOnlyResolveStillClosingAtTheLimit_IsACompleteList(bool quiet)
    {
        // Arrange
        using var host = new V2Host(ct => ListThenClose(quiet, ct), limit: Reached);

        // Act
        using var response = await host.Client.SendAsync(Request(listOnly: true)).WaitAsync(Patience);
        var lines = await LinesAsync(response);

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["chips"], lines.Select(Type));
        await host.GateFreeAsync();
    }

    [Theory]
    [InlineData("done", false, 200)]
    [InlineData("done", true, 200)]
    [InlineData("error", false, 404)]
    [InlineData("error", true, 404)]
    public async Task AFinishedStreamStillClosingAtTheLimit_GetsNoTimeLimitLine(string last, bool deaf, int expected)
    {
        // Arrange
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(ct => LastThenClose(last, deaf ? finish.Task : null, ct), limit: Reached);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();
        var countAtTheAnswer = host.Gate.CurrentCount;
        finish.SetResult();

        // Assert
        Assert.Equal(last == "done" ? ["chip", "done"] : ["error"], lines.Select(Type));
        Assert.Equal(expected, report.GetProperty("httpStatus").GetInt32());
        Assert.Equal(last == "done" ? "ok" : "failed", report.GetProperty("status").GetString());
        Assert.Equal(last == "done" ? null : "v2 stream failed", ErrorOf(report));
        if (deaf)
        {
            Assert.Equal(0, countAtTheAnswer);
        }

        await host.GateFreeAsync();
    }

    [Fact]
    public async Task ACleanupCancelledByTheLimitAfterDone_AddsNoTimeLimitLine()
    {
        // Arrange
        using var host = new V2Host(
            ct => new OwnCleanup(async () => await Task.Delay(Timeout.InfiniteTimeSpan, ct)), limit: Reached);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(["done"], lines.Select(Type));
        Assert.Equal(502, report.GetProperty("httpStatus").GetInt32());
        await host.GateFreeAsync();
    }

    // End to end: nothing that happens to the cleanup changes an answer already written

    [Theory]
    [InlineData("done", false)]
    [InlineData("done", true)]
    [InlineData("error", false)]
    [InlineData("error", true)]
    public async Task ACleanupThatFailsAfterTheLastLine_AddsNoLine(string last, bool atTheLimit)
    {
        // Arrange
        using var host = new V2Host(ct => LastThenFail(last, atTheLimit, ct), limit: atTheLimit ? Reached : TimeSpan.FromMinutes(5));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);
        var report = await host.Reports.ReadAsync();

        // Assert
        Assert.Equal(last == "done" ? ["chip", "done"] : ["error"], lines.Select(Type));
        Assert.Equal(last == "done" ? 200 : 404, report.GetProperty("httpStatus").GetInt32());
        await host.GateFreeAsync();
    }

    [Fact]
    public async Task ADisposeThatFailsAfterDone_AddsNoLine()
    {
        // Arrange
        using var host = new V2Host(
            _ => new OwnCleanup(() => throw new InvalidOperationException("fictional cleanup failure")), limit: TimeSpan.FromMinutes(5));

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var lines = await LinesAsync(response);

        // Assert
        Assert.Equal(["done"], lines.Select(Type));
        await host.GateFreeAsync();
    }

    // End to end: what the log says about a cleanup that failed (local-service #103)

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACleanupThatFailsAfterTheLastLine_IsAWarning(bool inDispose)
    {
        // Arrange
        var log = new ListLoggerProvider();
        using var host = new V2Host(
            ct => inDispose
                ? new OwnCleanup(() => throw new InvalidOperationException("fictional cleanup failure"))
                : LastThenFail("done", false, ct),
            limit: TimeSpan.FromMinutes(5), log: log);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        await LinesAsync(response);
        await host.GateFreeAsync();

        // Assert
        var line = Assert.Single(log.Snapshot(), IsCleanupFailure);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.IsType<InvalidOperationException>(line.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACleanupCancelledAfterTheLastLine_IsOnlyADebugLine(bool inDispose)
    {
        // Arrange
        var log = new ListLoggerProvider();
        using var host = new V2Host(
            ct => inDispose
                ? new OwnCleanup(async () => await Task.Delay(Timeout.InfiniteTimeSpan, ct))
                : LastThenClose("done", null, ct),
            limit: Reached, log: log);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        await LinesAsync(response);
        await host.GateFreeAsync();

        // Assert
        var line = Assert.Single(log.Snapshot(), IsCleanupFailure);
        Assert.Equal(LogLevel.Debug, line.Level);
    }

    [Fact]
    public async Task ACleanupStillRunningAfterDone_GetsNoProgressLines()
    {
        // Arrange
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(_ => DoneThenClose(closing, finish.Task, CancellationToken.None),
            limit: TimeSpan.FromMinutes(5), progressInterval: TimeSpan.FromMilliseconds(20));
        var request = host.Client.SendAsync(Request(progress: true));

        // Act
        await closing.Task.WaitAsync(Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        finish.SetResult();
        using var response = await request.WaitAsync(Patience);
        var lines = await LinesAsync(response);

        // Assert
        Assert.Equal("done", Type(lines[^1]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACallerThatLeavesAfterDone_IsStillReportedOk(bool deaf)
    {
        // Arrange
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(ct => DoneThenClose(closing, deaf ? finish.Task : null, ct), limit: TimeSpan.FromMinutes(5));
        using var cancel = new CancellationTokenSource();
        var response = await host.Client.SendAsync(Request(), HttpCompletionOption.ResponseHeadersRead, cancel.Token).WaitAsync(Patience);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        await ReadUntilAsync(reader, line => Type(line) == "done");
        await closing.Task.WaitAsync(Patience);

        // Act
        await cancel.CancelAsync();
        response.Dispose();
        var report = await host.Reports.ReadAsync();
        finish.SetResult();

        // Assert
        Assert.Equal("ok", report.GetProperty("status").GetString());
        Assert.Equal(200, report.GetProperty("httpStatus").GetInt32());
        await host.GateFreeAsync();
    }

    [Fact]
    public async Task TimeSpentClosingAfterTheLimit_IsNotTimeTried()
    {
        // Arrange: tried for at most the 2s limit; the failure is only handled after the 2s unwind that follows it.
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new V2Host(_ => Deaf(finish.Task), limit: Reached,
            minimumTryToReport: Reached * 1.5, unwindGrace: Reached);

        // Act
        using var response = await host.Client.SendAsync(Request()).WaitAsync(Patience);
        var reported = await host.Reports.AnyWithinAsync(TimeSpan.FromMilliseconds(500));
        finish.SetResult();

        // Assert
        Assert.Equal(HttpStatusCode.GatewayTimeout, response.StatusCode);
        Assert.False(reported);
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
            work.Task, () => null, () => Task.CompletedTask, TimeSpan.FromMilliseconds(50), t => abandoned = t, limit.Token);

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

    private static async IAsyncEnumerable<object> Watched(TaskCompletionSource cancelled, [EnumeratorCancellation] CancellationToken ct)
    {
        // Not a ct.Register held with `using`: the plugin can unwind, and unregister it, before the callback has run.
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }
        finally
        {
            if (ct.IsCancellationRequested)
            {
                cancelled.TrySetResult();
            }
        }

        yield break;
    }

    private static async IAsyncEnumerable<object> Quiet(bool chipFirst, [EnumeratorCancellation] CancellationToken ct)
    {
        if (chipFirst)
        {
            yield return new FakeEvent("chip", Url: Playlist);
        }

        await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, ct));
    }

    private static async IAsyncEnumerable<object> SlowToClose(Task closed)
    {
        try
        {
            await Task.CompletedTask;
            yield return new FakeEvent("chip", Url: Playlist);
        }
        finally
        {
            await closed;
        }
    }

    /// <summary>A list-only resolve: the whole list, then a browser still closing when the limit passes.</summary>
    private static async IAsyncEnumerable<object> ListThenClose(bool quiet, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new FakeEvent("chips");
        var closing = Task.Delay(Timeout.InfiniteTimeSpan, ct);
        await (quiet ? Task.WhenAny(closing) : closing);
    }

    /// <summary>The last line of a page, then a cleanup that is cancelled at the limit, or ignores it until told.</summary>
    private static async IAsyncEnumerable<object> LastThenClose(string last, Task? deafUntil, [EnumeratorCancellation] CancellationToken ct)
    {
        if (last == "done")
        {
            yield return new FakeEvent("chip", Url: Playlist);
            yield return new FakeEvent("done");
        }
        else
        {
            yield return new FakeEvent("error", 404, "no chips");
        }

        await (deafUntil ?? Task.Delay(Timeout.InfiniteTimeSpan, ct));
    }

    /// <summary>The last line of a page, then a cleanup that fails with something other than a cancellation.</summary>
    private static async IAsyncEnumerable<object> LastThenFail(string last, bool atTheLimit, [EnumeratorCancellation] CancellationToken ct)
    {
        if (last == "done")
        {
            yield return new FakeEvent("chip", Url: Playlist);
            yield return new FakeEvent("done");
        }
        else
        {
            yield return new FakeEvent("error", 404, "no chips");
        }

        if (atTheLimit)
        {
            await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, ct));
        }

        throw new InvalidOperationException("fictional cleanup failure");
    }

    /// <summary>A whole answer, then a cleanup that says it has started and takes until cancelled, or until told.</summary>
    private static async IAsyncEnumerable<object> DoneThenClose(
        TaskCompletionSource closing, Task? deafUntil, [EnumeratorCancellation] CancellationToken ct)
    {
        yield return new FakeEvent("chip", Url: Playlist);
        yield return new FakeEvent("done");
        closing.TrySetResult();
        await (deafUntil ?? Task.Delay(Timeout.InfiniteTimeSpan, ct));
    }

    /// <summary>A stream that is not a compiler iterator: its cleanup is its own, after the end of the stream.</summary>
    private sealed class OwnCleanup(Func<ValueTask> cleanup) : IAsyncEnumerable<object>, IAsyncEnumerator<object>
    {
        private int _moves;

        public object Current { get; } = new FakeEvent("done");

        public IAsyncEnumerator<object> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(_moves++ == 0);

        public ValueTask DisposeAsync() => cleanup();
    }

    // Helpers

    private static string? Type(JsonElement line) => line.GetProperty("type").GetString();

    private static bool IsCleanupFailure(LogLine line) =>
        line.Message.Contains("cleanup after the last line failed", StringComparison.Ordinal);

    private static string? ErrorOf(JsonElement report) =>
        report.TryGetProperty("error", out var error) ? error.GetString() : null;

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

    private static HttpRequestMessage Request(bool progress = false, bool listOnly = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v2") { Content = JsonContent.Create(new { pageUrl = "https://pages.example.test/match", listOnly }) };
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
        private readonly SemaphoreSlim _ended = new(0);

        public V2Host(
            Func<CancellationToken, IAsyncEnumerable<object>> stream,
            TimeSpan limit,
            TimeSpan? relayedLimit = null,
            TimeSpan? progressInterval = null,
            TimeSpan? minimumTryToReport = null,
            bool failProgressWrites = false,
            TimeSpan? stallEventWrites = null,
            TimeSpan? unwindGrace = null,
            ListLoggerProvider? log = null)
        {
            _plugins = new ScriptedPlugins(stream);
            var settings = new V2RequestSettings
            {
                DirectLimit = limit,
                RelayedLimit = relayedLimit ?? limit,
                ProgressInterval = progressInterval ?? TimeSpan.FromMinutes(5),
                UnwindGrace = unwindGrace ?? TimeSpan.FromMilliseconds(100),
                MinimumTryToReport = minimumTryToReport ?? TimeSpan.Zero,
                Gate = Gate,
            };
            _factory = _root.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPluginHost>();
                services.AddSingleton<IPluginHost>(_plugins);
                services.RemoveAll<V2RequestSettings>();
                services.AddSingleton(settings);
                services.AddSingleton<IStartupFilter>(new FromLoopback(
                    _ended,
                    failProgressWrites ? "\"progress\"" : stallEventWrites is null ? null : "\"chip\"",
                    stallEventWrites));
                var readiness = new BrowserReadiness();
                readiness.Set(BrowserState.Ready);
                services.RemoveAll<BrowserReadiness>();
                services.AddSingleton(readiness);
                services.AddHttpClient<ScrapeHealthReporter>().ConfigurePrimaryHttpMessageHandler(() => Reports);
                if (log is not null)
                {
                    services.AddLogging(l => l.AddProvider(log).AddFilter<ListLoggerProvider>(null, LogLevel.Debug));
                }
            }));
            Client = _factory.CreateClient();
        }

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public CapturedReports Reports { get; } = new();

        public HttpClient Client { get; }

        public int Streams => _plugins.Streams;

        public async Task RequestEndedAsync() =>
            Assert.True(await _ended.WaitAsync(Patience), "the server did not end the request");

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

    /// <summary>
    /// The test server has no remote address; the relay header is only accepted from loopback. Also says when a request has
    /// ended on the server, and can make the write of one kind of line fail, as a dropped caller would, or stall.
    /// </summary>
    private sealed class FromLoopback(SemaphoreSlim ended, string? marker, TimeSpan? stall) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Loopback;
                if (marker is not null)
                {
                    context.Response.Body = new TroubledBody(context.Response.Body, marker, stall);
                }

                try
                {
                    await rest(context);
                }
                finally
                {
                    ended.Release();
                }
            });
            next(app);
        };
    }

    private sealed class TroubledBody(Stream inner, string marker, TimeSpan? stall) : Stream
    {
        private int _failed;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (System.Text.Encoding.UTF8.GetString(buffer.Span).Contains(marker, StringComparison.Ordinal))
            {
                if (stall is { } wait)
                {
                    await Task.Delay(wait, cancellationToken);
                }
                else if (Interlocked.Exchange(ref _failed, 1) == 0)
                {
                    // Once: a real dropped caller cancels the request, so nothing later would be written for it.
                    throw new IOException("fictional dropped caller");
                }
            }

            await inner.WriteAsync(buffer, cancellationToken);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ScriptedPlugins(Func<CancellationToken, IAsyncEnumerable<object>> stream) : IPluginHost
    {
        private int _streams;

        public int Streams => Volatile.Read(ref _streams);

        public object? Find(IServiceProvider services, string operation) => new object();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy, bool phonePath) => new MemoryStream();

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
