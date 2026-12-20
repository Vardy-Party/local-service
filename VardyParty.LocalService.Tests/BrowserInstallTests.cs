using System.Net;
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

    private BrowserInstallService Create(Func<string[], int> install, BrowserReadiness readiness) =>
        new(_root, install, readiness, NullLogger<BrowserInstallService>.Instance);

    // Unit
    [Fact]
    public void BrowserReadiness_StartsReadyAndIsNotReadyOnlyWhileInstalling()
    {
        // Arrange
        var readiness = new BrowserReadiness();

        // Act
        var initial = readiness.IsReady;
        readiness.Set(BrowserState.Installing);
        var installing = readiness.IsReady;
        readiness.Set(BrowserState.Failed);
        var failed = readiness.IsReady;

        // Assert
        Assert.True(initial);
        Assert.False(installing);
        Assert.True(failed);
    }

    [Theory]
    [InlineData("/play/https%3A%2F%2Fexample.test", true)]
    [InlineData("/play", true)]
    [InlineData("/PLAY/x", true)]
    [InlineData("/v2", true)]
    [InlineData("/v2/", true)]
    [InlineData("/health", false)]
    [InlineData("/vpn/profile", false)]
    [InlineData("/v2x", false)]
    [InlineData("/playlist", false)]
    public void NeedsBrowser_MatchesOnlyPlayAndV2(string path, bool expected)
    {
        // Arrange
        var pathString = new PathString(path);

        // Act
        var needs = BrowserReadinessGate.NeedsBrowser(pathString);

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
    public async Task StartAsync_WhenTheInstallFails_EndsFailedAndNeverThrows()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        var service = Create(_ => 1, readiness);

        // Act
        await service.StartAsync(CancellationToken.None);
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal(BrowserState.Failed, readiness.State);
    }

    [Fact]
    public async Task StopAsync_DuringTheDownload_ReturnsAtOnce()
    {
        // Arrange
        var readiness = new BrowserReadiness();
        using var release = new ManualResetEventSlim();
        var service = Create(_ => { release.Wait(TimeSpan.FromSeconds(30)); return 0; }, readiness);
        await service.StartAsync(CancellationToken.None);

        // Act
        var stop = service.StopAsync(CancellationToken.None);
        var finished = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)));
        release.Set();

        // Assert
        Assert.Same(stop, finished);
    }

    // E2E
    private sealed class InstallingFactory(BrowserState state) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "true");
            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            builder.ConfigureTestServices(services =>
            {
                var readiness = new BrowserReadiness();
                readiness.Set(state);
                services.AddSingleton(readiness);
            });
        }
    }

    [Fact]
    public async Task WhileInstalling_HealthAnswersAndPlayAndV2FailFastWithRetryAfter()
    {
        // Arrange
        await using var factory = new InstallingFactory(BrowserState.Installing);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vardy-Vpn", "0");

        // Act
        using var health = await client.GetAsync("/health");
        using var play = await client.GetAsync("/play/https%3A%2F%2Fexample.test");
        using var v2 = await client.PostAsync("/v2", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));

        // Assert
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("browserReady").GetBoolean());
        Assert.Equal("installing", doc.RootElement.GetProperty("browser").GetString());
        foreach (var response in new[] { play, v2 })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal(BrowserReadiness.RetryAfterSeconds.ToString(), response.Headers.RetryAfter!.Delta!.Value.TotalSeconds.ToString());
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True(body.RootElement.GetProperty("retryable").GetBoolean());
        }
    }

    [Fact]
    public async Task WhenReady_HealthSaysSoAndV2IsNotRefusedByTheGate()
    {
        // Arrange
        await using var factory = new InstallingFactory(BrowserState.Ready);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vardy-Vpn", "0");

        // Act
        using var health = await client.GetAsync("/health");
        using var v2 = await client.PostAsync("/v2", new StringContent("{\"pageUrl\":\"\"}", System.Text.Encoding.UTF8, "application/json"));

        // Assert
        using var doc = JsonDocument.Parse(await health.Content.ReadAsStringAsync());
        Assert.True(doc.RootElement.GetProperty("browserReady").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, v2.StatusCode);
    }
}
