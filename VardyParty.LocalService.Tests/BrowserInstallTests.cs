using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>The browser install runs in the background; /health and the gate say so (issue 30).</summary>
public sealed class BrowserInstallTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-pw-bg-test", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void PutBoth()
    {
        Put("chromium_headless_shell-9001", Path.Combine("chrome-headless-shell-linux64", "chrome-headless-shell"));
        Put("chromium-9001", Path.Combine("chrome-linux64", "chrome"));
    }

    private void Put(string folder, string relativeExecutable)
    {
        var file = Path.Combine(_root, folder, relativeExecutable);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
    }

    private BrowserInstallService Create(
        Func<string[], int> install,
        BrowserReadiness readiness,
        TimeSpan[]? delays = null,
        Func<IReadOnlyCollection<int>>? drivers = null,
        Action<int>? kill = null) =>
        new(_root, install, readiness, NullLogger<BrowserInstallService>.Instance, delays ?? [TimeSpan.Zero], () => [.. (drivers?.Invoke() ?? []).Select(pid => new ProcessId(pid))], id => kill?.Invoke(id.Pid));

    // Unit
    [Fact]
    public void BrowserReadiness_IsReadyOnlyWhenReadyAndInstallingOnlyWhileInstalling()
    {
        // Arrange
        var readiness = new BrowserReadiness();

        // Act
        var initial = (readiness.IsReady, readiness.IsInstalling);
        readiness.Set(BrowserState.Installing);
        var installing = (readiness.IsReady, readiness.IsInstalling);
        readiness.Set(BrowserState.Failed);
        var failed = (readiness.IsReady, readiness.IsInstalling);

        // Assert
        Assert.Equal((true, false), initial);
        Assert.Equal((false, true), installing);
        Assert.Equal((false, false), failed);
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test", false, true)]
    [InlineData("/play", false, true)]
    [InlineData("/PLAY/x", false, true)]
    [InlineData("/v2", false, true)]
    [InlineData("/v2/", false, true)]
    [InlineData("/v2", true, false)] // an explicit Chrome serves V2 without the download
    [InlineData("/play/x", true, true)] // V1 always needs the headless shell
    [InlineData("/health", false, false)]
    [InlineData("/vpn/profile", false, false)]
    [InlineData("/v2x", false, false)]
    [InlineData("/playlist", false, false)]
    public void NeedsDownloadedBrowser_MatchesPlayAndV2OnlyAndSparesV2WithAnExplicitChrome(string path, bool explicitChrome, bool expected)
    {
        // Arrange
        var pathString = new PathString(path);

        // Act
        var needs = BrowserReadinessGate.NeedsDownloadedBrowser(pathString, explicitChrome);

        // Assert
        Assert.Equal(expected, needs);
    }

    // Business rule
    [Fact]
    public async Task StartAsync_WhenBrowsersArePresent_StaysReadyAndNeverInstalls()
    {
        // Arrange
        PutBoth();
        var readiness = new BrowserReadiness();
        var calls = 0;
        var service = Create(_ => { calls++; return 0; }, readiness);

        // Act
        await service.StartAsync(CancellationToken.None);
        await service.Running;

        // Assert
        Assert.Equal(BrowserState.Ready, readiness.State);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task StartAsync_WhenBrowsersAreMissing_ReturnsAtOnceAsInstallingThenBecomesReady()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var service = Create(_ =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            PutBoth();
            return 0;
        }, readiness);

        // Act
        await service.StartAsync(CancellationToken.None);
        var duringDownload = readiness.State;
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(BrowserState.Installing, duringDownload);
        Assert.Equal(BrowserState.Ready, readiness.State);
    }

    [Fact]
    public async Task StartAsync_WhenTheFirstAttemptFails_RetriesAfterTheBackoffAndBecomesReady()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        var attempts = 0;
        var states = new List<BrowserState>();
        var service = Create(_ =>
        {
            states.Add(readiness.State);
            if (++attempts == 1)
            {
                return 1;
            }

            PutBoth();
            return 0;
        }, readiness);

        // Act
        await service.StartAsync(CancellationToken.None);
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(2, attempts);
        Assert.All(states, s => Assert.Equal(BrowserState.Installing, s));
        Assert.Equal(BrowserState.Ready, readiness.State);
    }

    [Fact]
    public async Task StartAsync_WhenEveryAttemptFails_WaitsInFailedAndStopEndsTheLoop()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        using var failedOnce = new ManualResetEventSlim();
        var service = Create(
            _ => { failedOnce.Set(); return 1; },
            readiness,
            delays: [TimeSpan.FromMinutes(30)]);

        // Act
        await service.StartAsync(CancellationToken.None);
        Assert.True(failedOnce.Wait(TimeSpan.FromSeconds(10)));
        await WaitForAsync(() => readiness.State == BrowserState.Failed);
        var whileWaiting = readiness.State;
        await service.StopAsync(CancellationToken.None);
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(BrowserState.Failed, whileWaiting);
        Assert.False(readiness.IsReady);
    }

    [Fact]
    public async Task StopAsync_DuringTheDownload_ReturnsAtOnceKillsOnlyNewDriversAndClearsTheInstallLock()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var existing = 100; // a driver that was already running before this install
        var spawned = 200; // the one the installer started
        var drivers = new List<int> { existing };
        var killed = new List<int>();
        Directory.CreateDirectory(Path.Combine(_root, "__dirlock"));
        var service = Create(
            _ =>
            {
                lock (drivers)
                {
                    drivers.Add(spawned);
                }

                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            readiness,
            delays: [TimeSpan.FromMinutes(30)],
            drivers: () => { lock (drivers) { return [.. drivers]; } },
            kill: killed.Add);
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        var stop = service.StopAsync(CancellationToken.None);
        var finished = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)));
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Same(stop, finished);
        Assert.Equal([spawned], killed);
        Assert.False(Directory.Exists(Path.Combine(_root, "__dirlock")));
    }

    [Fact]
    public async Task StopAsync_DoesNotKillADriverThatStartedWhileTheInstallWasWaitingToRetry()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        using var release = new ManualResetEventSlim();
        using var secondStarted = new ManualResetEventSlim();
        var drivers = new List<int>();
        var killed = new List<int>();
        var attempts = 0;
        var service = Create(
            _ =>
            {
                if (Interlocked.Increment(ref attempts) == 1)
                {
                    return 1;
                }

                lock (drivers)
                {
                    drivers.Add(400); // this attempt's own driver
                }

                secondStarted.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            readiness,
            delays: [TimeSpan.FromMilliseconds(400)],
            drivers: () => { lock (drivers) { return [.. drivers]; } },
            kill: killed.Add);
        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => readiness.State == BrowserState.Failed);
        lock (drivers)
        {
            drivers.Add(300); // an unrelated driver that appears while the service waits in Failed
        }

        // Act
        Assert.True(secondStarted.Wait(TimeSpan.FromSeconds(10)));
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal([400], killed);
    }

    [Theory]
    [InlineData("app/.playwright/node/linux-x64/node", "app/.playwright", true)]
    [InlineData("app/.playwright", "app/.playwright", false)]
    [InlineData("app/.playwright-other/node", "app/.playwright", false)] // sibling folder sharing the prefix
    [InlineData("other/.playwright/node/node", "app/.playwright", false)] // another Playwright app's driver
    [InlineData("app/.playwright/../x/node", "app/.playwright", false)]
    public void IsUnderDriverRoot_MatchesOnlyThisHostsDriverFolder(string executable, string root, bool expected)
    {
        // Arrange
        var fullExecutable = Path.GetFullPath(Path.Combine(_root, executable));
        var fullRoot = Path.GetFullPath(Path.Combine(_root, root));

        // Act
        var under = BrowserInstallService.IsUnderDriverRoot(fullExecutable, fullRoot);

        // Assert
        Assert.Equal(expected, under);
    }

    [Fact]
    public void DriverRoot_PrefersTheSearchPathVariableThenTheAppFolder()
    {
        // Arrange
        var previous = Environment.GetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH");
        try
        {
            Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH", _root);

            // Act
            var configured = BrowserInstallService.DriverRoot();
            Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH", null);
            var fallback = BrowserInstallService.DriverRoot();

            // Assert
            Assert.Equal(Path.GetFullPath(_root), configured);
            Assert.Equal(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".playwright")), fallback);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH", previous);
        }
    }

    // E2E
    private class HostFactory(Action<IServiceCollection>? configure = null, bool bypassAuth = true) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            if (bypassAuth)
            {
                builder.UseSetting("Testing:BypassAuth", "true");
            }

            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            builder.ConfigureTestServices(services => configure?.Invoke(services));
        }
    }

    private static HostFactory WithState(BrowserState state, bool bypassAuth = true) => new(
        services =>
        {
            var readiness = new BrowserReadiness();
            readiness.Set(state);
            services.AddSingleton(readiness);
        },
        bypassAuth);

    private static HttpClient VpnOffClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vardy-Vpn", "0");
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task WhileInstalling_HealthAnswersAndPlayAndV2FailFastWithRetryAfter()
    {
        // Arrange
        await using var factory = WithState(BrowserState.Installing);
        using var client = VpnOffClient(factory);

        // Act
        using var health = await client.GetAsync("/health");
        using var play = await client.GetAsync("/play/https%3A%2F%2Fexample.test");
        using var v2 = await client.PostAsync("/v2", Json("{}"));

        // Assert
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("browserReady").GetBoolean());
        Assert.Equal("installing", doc.RootElement.GetProperty("browser").GetString());
        foreach (var response in new[] { play, v2 })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(BrowserReadiness.RetryAfterSeconds, response.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(body.RootElement.GetProperty("retryable").GetBoolean());
        }
    }

    [Fact]
    public async Task WhenTheInstallFailed_HealthSaysNotReadyButRequestsAreNotRefusedByTheGate()
    {
        // Arrange
        await using var factory = WithState(BrowserState.Failed);
        using var client = VpnOffClient(factory);

        // Act
        using var health = await client.GetAsync("/health");
        using var v2 = await client.PostAsync("/v2", Json("{\"pageUrl\":\"\"}"));

        // Assert
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("browserReady").GetBoolean());
        Assert.Equal("failed", doc.RootElement.GetProperty("browser").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, v2.StatusCode);
    }

    [Fact]
    public async Task WhenReady_HealthSaysSoAndV2IsNotRefusedByTheGate()
    {
        // Arrange
        await using var factory = WithState(BrowserState.Ready);
        using var client = VpnOffClient(factory);

        // Act
        using var health = await client.GetAsync("/health");
        using var v2 = await client.PostAsync("/v2", Json("{\"pageUrl\":\"\"}"));

        // Assert
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("browserReady").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, v2.StatusCode);
    }

    [Fact]
    public async Task WhileInstalling_AnUnauthenticatedCallerStillGetsTheAuthenticationAnswerNotA503()
    {
        // Arrange
        await using var factory = WithState(BrowserState.Installing, bypassAuth: false);
        using var client = VpnOffClient(factory);

        // Act
        using var play = await client.GetAsync("/play/https%3A%2F%2Fexample.test");
        using var v2 = await client.PostAsync("/v2", Json("{}"));

        // Assert
        Assert.Equal(HttpStatusCode.Unauthorized, play.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, v2.StatusCode);
    }

    [Fact]
    public async Task TheRegisteredInstallService_FlipsHealthFromInstallingToReadyWhenTheInstallEnds()
    {
        // Arrange
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        await using var factory = new HostFactory(services => services.AddBrowserInstall(_root, _ =>
        {
            started.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            PutBoth();
            return 0;
        }));
        using var client = VpnOffClient(factory);

        // Act
        Assert.True(started.Wait(TimeSpan.FromSeconds(20)) || await HealthStateAsync(client) is not null);
        var during = await HealthStateAsync(client);
        release.Set();
        await WaitForAsync(() => HealthStateAsync(client).GetAwaiter().GetResult() == "ready");
        var after = await HealthStateAsync(client);

        // Assert
        Assert.Equal("installing", during);
        Assert.Equal("ready", after);
    }

    private static async Task<string?> HealthStateAsync(HttpClient client)
    {
        using var health = await client.GetAsync("/health");
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("browser").GetString();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
        }
    }
}
