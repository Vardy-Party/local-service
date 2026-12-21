using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Issue 39: a stop during the download did not end the install driver on Linux, because the driver was looked up by
/// its executable path. It is now also found as a node process below this one, which does not depend on the path.
/// The real Linux cause of the first fix not working: the Node 24 that Playwright bundles reports its comm as <c>MainThread</c>, so a
/// lookup by comm never matched. A process is now named by its exe file. One real-process test stands in a <c>sleep</c> child; the other
/// is a two-level tree of copies of the shell named <c>node</c> whose comm is <c>MainThread</c>, like the installer's driver and download child.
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

    private static BrowserInstallService.ProcessEntry P(int pid, int parent, string name, long start = 0) => new(pid, parent, name, start);

    // Unit
    [Theory]
    [InlineData("4242 (node) S 4000 4242 4000 0 -1 4194560", 4242, 4000, "node", 0)]
    [InlineData("7 (Web Content (x) y) R 1 7 7 0 -1 0", 7, 1, "Web Content (x) y", 0)]
    [InlineData("12 (node) T 3 12 3 0 -1 0 0 0 0 0 0 0 0 0 20 0 1 0 987654 1", 12, 3, "node", 987654)]
    public void TryParseStat_ReadsPidParentNameAndStartEvenWhenTheNameHoldsSpacesAndBrackets(string line, int pid, int parent, string name, long start)
    {
        // Arrange
        var statLine = line;

        // Act
        var parsed = BrowserInstallService.TryParseStat(statLine, out var entry);

        // Assert
        Assert.True(parsed);
        Assert.Equal(new BrowserInstallService.ProcessEntry(pid, parent, name, start), entry);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a stat line")]
    [InlineData("12 (node)")]
    [InlineData("x (node) S 1")]
    [InlineData("12 (node) T 3 12 3 0 -1 0 0 0 0 0 0 0 0 0 20 0 1 0 notanumber 1")]
    public void TryParseStat_RejectsLinesThatAreNotStat(string line)
    {
        // Arrange
        var statLine = line;

        // Act
        var parsed = BrowserInstallService.TryParseStat(statLine, out _);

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
        Assert.Equal([101, 102], found.Select(p => p.Pid).OrderBy(p => p));
    }

    [Fact]
    public void DescendantsNamed_CarriesTheStartStampSoAReusedPidIsADifferentProcess()
    {
        // Arrange
        var before = BrowserInstallService.DescendantsNamed(10, "node", [P(500, 10, "node", start: 111)]);
        var after = BrowserInstallService.DescendantsNamed(10, "node", [P(500, 10, "node", start: 222)]);

        // Act
        var same = before.Single() == after.Single();

        // Assert
        Assert.False(same);
        Assert.Equal(500, before.Single().Pid);
        Assert.Equal(500, after.Single().Pid);
    }

    [Fact]
    public void SelectDrivers_OnLinux_StampsPathFoundProcessesWithTheProcStartAndSkipsOtherFolders()
    {
        // Arrange
        var root = Path.Combine(_root, ".playwright");
        var candidates = new (int Pid, string? Path, long DotNetStart)[]
        {
            (4242, Path.Combine(root, "node", "linux-x64", "node"), 638000000000000000), // ours, .NET ticks must not be used
            (4300, Path.Combine(_root, "other", "node"), 1),                            // another Playwright app
            (4400, null, 2),                                                             // path unreadable
        };

        // Act
        var found = BrowserInstallService.SelectDrivers(candidates, root, linux: true, pid => pid == 4242 ? 987654 : null);

        // Assert
        Assert.Equal([new ProcessId(4242, 987654)], found);
    }

    [Fact]
    public void SelectDrivers_OffLinux_UsesTheDotNetStartTime()
    {
        // Arrange
        var root = Path.Combine(_root, ".playwright");
        var candidates = new (int Pid, string? Path, long DotNetStart)[] { (7, Path.Combine(root, "node.exe"), 555) };

        // Act
        var found = BrowserInstallService.SelectDrivers(candidates, root, linux: false, _ => 1);

        // Assert
        Assert.Equal([new ProcessId(7, 555)], found);
    }

    [Fact]
    public void AProcessFoundByPathAndByTree_IsOneIdentityWhenBothUseTheProcStamp()
    {
        // Arrange
        var root = Path.Combine(_root, ".playwright");
        var byPath = BrowserInstallService.SelectDrivers([(600, Path.Combine(root, "node"), 1)], root, linux: true, _ => 60);
        var byTree = BrowserInstallService.DescendantsNamed(10, "node", [P(10, 1, "svc"), P(600, 10, "node", 60)]);

        // Act
        var merged = new HashSet<ProcessId>(byPath.Concat(byTree));

        // Assert
        Assert.Single(merged);
    }

    // Business rule
    private BrowserInstallService Service(
        Func<string[], int> install,
        Func<IReadOnlyCollection<ProcessId>> list,
        Action<ProcessId> kill,
        ILogger<BrowserInstallService>? logger = null) =>
        new(_root, install, new BrowserReadiness(), logger ?? NullLogger<BrowserInstallService>.Instance, [TimeSpan.FromMinutes(30)], list, kill);

    [Fact]
    public async Task StopAsync_KillsTheInstallDriverAndItsDownloadChildEvenWhenNoPathMatches_AndSparesADriverThatWasAlreadyRunning()
    {
        // Arrange — the process table as /proc shows it: this service is pid 10, an old node child (500) was there before the install.
        var table = new List<BrowserInstallService.ProcessEntry> { P(10, 1, "VardyParty.Loca"), P(500, 10, "node", 50) };
        var killed = new List<ProcessId>();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        Directory.CreateDirectory(Path.Combine(_root, "__dirlock"));
        var service = Service(
            _ =>
            {
                lock (table)
                {
                    table.Add(P(600, 10, "node", 60)); // cli.js install chromium
                    table.Add(P(601, 600, "node", 61)); // oopDownloadBrowserMain.js
                }

                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            () => { lock (table) { return BrowserInstallService.DescendantsNamed(10, "node", table); } },
            killed.Add);
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal([600, 601], killed.Select(p => p.Pid).OrderBy(p => p));
        Assert.False(Directory.Exists(Path.Combine(_root, "__dirlock")));
    }

    [Fact]
    public async Task StopAsync_AlsoEndsAnyNewNodeChildOfTheService_ButNeverOneOutsideItsOwnTree()
    {
        // Arrange — documented rule (issue 39, review T15): every node process below this service that was not there when
        // the attempt started is ended by a stop, whoever started it (the service is going down and would drop it anyway).
        // A node process outside the service's tree is never touched.
        var table = new List<BrowserInstallService.ProcessEntry> { P(10, 1, "VardyParty.Loca"), P(900, 1, "node", 90) };
        var killed = new List<ProcessId>();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var service = Service(
            _ =>
            {
                lock (table)
                {
                    table.Add(P(700, 10, "node", 70)); // the installer's driver
                    table.Add(P(710, 10, "node", 71)); // a node child started by something else in the service
                }

                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            () => { lock (table) { return BrowserInstallService.DescendantsNamed(10, "node", table); } },
            killed.Add);
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal([700, 710], killed.Select(p => p.Pid).OrderBy(p => p));
        Assert.DoesNotContain(killed, p => p.Pid == 900);
    }

    [Fact]
    public async Task StopAsync_WhenAnOldDriverExitedAndItsPidWasReusedByTheNewDriver_StillKillsTheNewOne()
    {
        // Arrange — pid 500 was running at the start; it exits and the new driver gets pid 500 with another start stamp.
        var table = new List<BrowserInstallService.ProcessEntry> { P(500, 10, "node", 50) };
        var killed = new List<ProcessId>();
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var service = Service(
            _ =>
            {
                lock (table)
                {
                    table.Clear();
                    table.Add(P(500, 10, "node", 99));
                }

                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            () => { lock (table) { return BrowserInstallService.DescendantsNamed(10, "node", table); } },
            killed.Add);
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Equal([new ProcessId(500, 99)], killed);
    }

    [Fact]
    public async Task StopAsync_WhenADownloadRunsButNoProcessIsFound_LogsAWarning()
    {
        // Arrange
        var log = new ListLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(log));
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var service = Service(_ => { started.Set(); release.Wait(TimeSpan.FromSeconds(30)); return 1; }, () => [], _ => { }, factory.CreateLogger<BrowserInstallService>());
        await service.StartAsync(CancellationToken.None);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));

        // Act
        await service.StopAsync(CancellationToken.None);
        release.Set();
        await service.Running.WaitAsync(TimeSpan.FromSeconds(10));

        // Assert
        Assert.Contains(log.Snapshot(), l => l.Level == LogLevel.Warning && l.Message.Contains("no install driver process was found", StringComparison.Ordinal));
    }

    // E2E: real child processes on Linux, where the defect was
    [LinuxFact]
    public async Task StopAsync_OnLinux_EndsARealInstallChildEvenWhenItIsFrozen()
    {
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
        try
        {
            await service.StartAsync(CancellationToken.None);
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            using (var freeze = Process.Start("kill", $"-STOP {child!.Id}")!)
            {
                await freeze.WaitForExitAsync();
            }

            // Act
            await service.StopAsync(CancellationToken.None);
            var exited = child.WaitForExit(5000);

            // Assert
            Assert.True(exited, "the frozen install child must be killed by the stop");
        }
        finally
        {
            release.Set();
            if (child is { HasExited: false })
            {
                child.Kill(entireProcessTree: true);
            }

            child?.Dispose();
        }
    }

    // Unit
    [Theory]
    [InlineData("/home/u/app/.playwright/node/linux-x64/node", "node")]
    [InlineData("/home/u/app/.playwright/node/linux-x64/node (deleted)", "node")]
    [InlineData("node", "node")]
    [InlineData("/usr/bin/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ImageFileName_IsTheProgramFileNameNotItsDirectory(string? path, string? expected)
    {
        // Arrange
        var programPath = path;

        // Act
        var name = BrowserInstallService.ImageFileName(programPath);

        // Assert
        Assert.Equal(expected, name);
    }

    // Business rule: Node 24 reports "MainThread" as comm, so the program name (not comm) decides what a driver is
    [Fact]
    public void DescendantsNamed_FindsADriverByItsProgramNameEvenThoughItsCommIsMainThread()
    {
        // Arrange — the table the Linux reader builds: Name is the exe file name, which replaced comm "MainThread"
        var table = new[] { P(10, 1, "VardyParty.Loca"), P(500, 10, "node", 50), P(501, 500, "node", 51), P(900, 1, "node", 90) };

        // Act
        var found = BrowserInstallService.DescendantsNamed(10, "node", table);

        // Assert
        Assert.Equal([new ProcessId(500, 50), new ProcessId(501, 51)], found.OrderBy(p => p.Pid));
    }

    // E2E: a real two-level tree like the Playwright installer's (driver, then its download child), both reporting comm "MainThread"
    [LinuxFact]
    public async Task StopAsync_OnLinux_EndsTheDriverAndItsDownloadChildWhoseCommIsMainThreadAndSparesOthers()
    {
        // Arrange — a copy of the shell named "node" stands in for the bundled node
        Directory.CreateDirectory(_root);
        var fakeNode = Path.Combine(_root, "node");
        File.Copy("/bin/sh", fakeNode);
        File.SetUnixFileMode(fakeNode, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const string renameComm = "echo MainThread > /proc/self/comm; ";
        var bystander = Process.Start(new ProcessStartInfo(fakeNode, ["-c", renameComm + "sleep 120; :"]) { UseShellExecute = false })!;
        Process? driver = null;
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var service = new BrowserInstallService(
            _root,
            _ =>
            {
                // driver (node) -> download child (node) -> sleep, the shape of "cli.js install" -> "oopDownloadBrowserMain.js"
                var inner = renameComm + "sleep 120; :";
                driver = Process.Start(new ProcessStartInfo(fakeNode, ["-c", renameComm + "'" + fakeNode + "' -c '" + inner + "'; :"]) { UseShellExecute = false })!;
                started.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                return 1;
            },
            new BrowserReadiness(),
            NullLogger<BrowserInstallService>.Instance,
            [TimeSpan.FromMinutes(30)],
            () => BrowserInstallService.ListInstallProcesses(_root));
        try
        {
            // The bystander was started before the attempt: the baseline excludes it, and it is not below the driver either.
            await service.StartAsync(CancellationToken.None);
            Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
            await Task.Delay(500);
            var before = BrowserInstallService.ListInstallProcesses(_root);
            Assert.True(before.Count >= 3, "the lookup must see the bystander, the driver and the download child although comm is MainThread");

            // Act
            await service.StopAsync(CancellationToken.None);
            var driverEnded = driver!.WaitForExit(5000);

            // Assert
            Assert.True(driverEnded, "the install driver must be ended by the stop");
            Assert.False(bystander.HasExited, "a node process that was running before the attempt must be spared");
            await Task.Delay(300);
            Assert.DoesNotContain(BrowserInstallService.ListInstallProcesses(_root), p => p.Pid != bystander.Id);
        }
        finally
        {
            release.Set();
            foreach (var p in new[] { driver, bystander })
            {
                if (p is { HasExited: false })
                {
                    p.Kill(entireProcessTree: true);
                }

                p?.Dispose();
            }
        }
    }
}
