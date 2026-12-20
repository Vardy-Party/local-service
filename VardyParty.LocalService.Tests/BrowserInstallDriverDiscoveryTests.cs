using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 39: a stop during the download did not end the install driver on Linux, because the driver was looked up by
/// its executable path. It is now also found as a node process below this one, which does not depend on the path.
/// </summary>
public sealed class BrowserInstallDriverDiscoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vardy-pw-driver-test", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static BrowserInstallService.ProcessEntry P(int pid, int parent, string name) => new(pid, parent, name);

    // Unit
    [Theory]
    [InlineData("4242 (node) S 4000 4242 4000 0 -1 4194560", 4242, 4000, "node")]
    [InlineData("7 (Web Content (x) y) R 1 7 7 0 -1 0", 7, 1, "Web Content (x) y")]
    [InlineData("12 (node) T 3 12 3 0 -1 0", 12, 3, "node")]
    public void TryParseStat_ReadsPidParentAndNameEvenWhenTheNameHoldsSpacesAndBrackets(string line, int pid, int parent, string name)
    {
        // Arrange
        // Act
        var parsed = BrowserInstallService.TryParseStat(line, out var entry);

        // Assert
        Assert.True(parsed);
        Assert.Equal(new BrowserInstallService.ProcessEntry(pid, parent, name), entry);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a stat line")]
    [InlineData("12 (node)")]
    [InlineData("x (node) S 1")]
    public void TryParseStat_RejectsLinesThatAreNotStat(string line)
    {
        // Arrange
        // Act
        var parsed = BrowserInstallService.TryParseStat(line, out _);

        // Assert
        Assert.False(parsed);
    }

    [Fact]
    public void DescendantsNamed_ReturnsChildrenAndGrandchildrenWithTheNameButNeitherTheRootNorOtherTrees()
    {
        // Arrange
        var table = new[]
        {
            P(100, 1, "node"),  // the root itself, named node
            P(101, 100, "node"), // child
            P(102, 101, "node"), // grandchild (the download)
            P(103, 100, "chrome"), // child with another name
            P(200, 1, "node"),  // unrelated tree
            P(201, 200, "node"),
        };

        // Act
        var found = BrowserInstallService.DescendantsNamed(100, "node", table);

        // Assert
        Assert.Equal([101, 102], found.OrderBy(p => p));
    }

    // Business rule
    [Fact]
    public async Task StopAsync_KillsTheInstallDriverAndItsDownloadChildEvenWhenNoPathMatches_AndSpareADriverThatWasAlreadyRunning()
    {
        // Arrange — the process table as /proc shows it: this service is pid 10, an old node child (500) was there before the install.
        var table = new List<BrowserInstallService.ProcessEntry> { P(10, 1, "VardyParty.Loca"), P(500, 10, "node") };
        var killed = new List<int>();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        Directory.CreateDirectory(Path.Combine(_root, "__dirlock"));
        var readiness = new BrowserReadiness();
        var service = new BrowserInstallService(
            _root,
            _ =>
            {
                lock (table)
                {
                    table.Add(P(600, 10, "node")); // cli.js install chromium
                    table.Add(P(601, 600, "node")); // oopDownloadBrowserMain.js
                }

                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            readiness,
            NullLogger<BrowserInstallService>.Instance,
            [TimeSpan.FromMinutes(30)],
            () => { lock (table) { return BrowserInstallService.DescendantsNamed(10, "node", table); } },
            killed.Add);
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal([600, 601], killed.OrderBy(p => p));
        Assert.False(Directory.Exists(Path.Combine(_root, "__dirlock")));
    }

    // E2E: real child processes on Linux, where the defect was
    [Fact]
    public async Task StopAsync_OnLinux_EndsARealInstallChildEvenWhenItIsFrozen()
    {
        if (!OperatingSystem.IsLinux())
        {
            return; // the /proc based lookup is Linux only; the Windows path lookup has its own tests
        }

        // Arrange — "sleep" stands in for the node driver; the install delegate starts it like the Playwright installer does.
        Process? child = null;
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var service = new BrowserInstallService(
            _root,
            _ =>
            {
                child = Process.Start(new ProcessStartInfo("sleep", "120") { UseShellExecute = false })!;
                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            new BrowserReadiness(),
            NullLogger<BrowserInstallService>.Instance,
            [TimeSpan.FromMinutes(30)],
            () => BrowserInstallService.ListInstallProcesses(_root, "sleep"));
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Process.Start("kill", $"-STOP {child!.Id}")!.WaitForExit();

        // Act
        var stopwatch = Stopwatch.StartNew();
        await service.StopAsync(CancellationToken.None);
        var exited = child.WaitForExit(5000);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.True(exited, "the frozen install child must be killed by the stop");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10));
        child.Dispose();
    }
}