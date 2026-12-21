using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Runs the Playwright browser install off the startup path, so the service listens and answers
/// <c>/health</c> while the ~620 MB download runs. <see cref="BrowserReadiness"/> says
/// <see cref="BrowserState.Installing"/> during an attempt and <see cref="BrowserState.Failed"/> between attempts;
/// a failed attempt is retried on a bounded backoff on the same thread, so two installs never overlap.
/// A stop kills the Playwright node driver this install started (the installer runs it as a child process that
/// would otherwise outlive the service) and clears the install lock it held.
/// </summary>
public sealed class BrowserInstallService : IHostedService
{
    /// <summary>Waits before retry 1, 2, 3; the last one repeats.</summary>
    public static readonly TimeSpan[] DefaultRetryDelays =
        [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)];

    private readonly string _browsersPath;
    private readonly Func<string[], int> _install;
    private readonly BrowserReadiness _readiness;
    private readonly ILogger<BrowserInstallService> _logger;
    private readonly TimeSpan[] _retryDelays;
    private readonly Func<IReadOnlyCollection<ProcessId>> _listDrivers;
    private readonly Action<ProcessId> _kill;
    private readonly CancellationTokenSource _stopping = new();
    private HashSet<ProcessId> _baseline = [];
    private Task _running = Task.CompletedTask;

    public BrowserInstallService(
        string browsersPath,
        Func<string[], int> install,
        BrowserReadiness readiness,
        ILogger<BrowserInstallService> logger,
        TimeSpan[]? retryDelays = null,
        Func<IReadOnlyCollection<ProcessId>>? listDrivers = null,
        Action<ProcessId>? kill = null)
    {
        _browsersPath = browsersPath;
        _install = install;
        _readiness = readiness;
        _logger = logger;
        _retryDelays = retryDelays is { Length: > 0 } ? retryDelays : DefaultRetryDelays;
        _listDrivers = listDrivers ?? (() => ListInstallProcesses(DriverRoot(), "node", message => _logger.LogWarning("{Message}", message)));
        _kill = kill ?? KillTree;
    }

    internal Task Running => _running;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!PlaywrightBrowsers.NeedsInstall(_browsersPath))
        {
            _readiness.Set(BrowserState.Ready);
            return Task.CompletedTask;
        }

        // Set before returning so the very first request already sees it.
        _readiness.Set(BrowserState.Installing);
        Volatile.Write(ref _baseline, [.. _listDrivers()]);
        _logger.LogInformation("Playwright browsers are missing: installing in the background. /health reports browserReady=false and /play and /v2 answer 503 until it finishes.");

        // The installer is synchronous and cannot be cancelled; a dedicated background thread never keeps
        // the process alive, and StopAsync deals with the driver child it started.
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running = done.Task;
        new Thread(() =>
        {
            try
            {
                Loop();
            }
            catch (Exception ex)
            {
                _readiness.Set(BrowserState.Failed);
                _logger.LogError(ex, "Playwright browser install loop crashed.");
            }
            finally
            {
                done.TrySetResult();
            }
        })
        {
            IsBackground = true,
            Name = "playwright-browser-install",
        }.Start();
        return Task.CompletedTask;
    }

    private void Loop()
    {
        for (var attempt = 0; !_stopping.IsCancellationRequested; attempt++)
        {
            _readiness.Set(BrowserState.Installing);
            // Only drivers that appear during this attempt are ours: one that started while we waited in Failed is not.
            Volatile.Write(ref _baseline, [.. _listDrivers()]);
            try
            {
                PlaywrightBrowsers.EnsureInstalled(_browsersPath, _install, Console.Out, Console.Error);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Playwright browser install attempt {Attempt} crashed.", attempt + 1);
            }

            if (!PlaywrightBrowsers.NeedsInstall(_browsersPath))
            {
                _readiness.Set(BrowserState.Ready);
                _logger.LogInformation("Playwright browsers are ready.");
                return;
            }

            if (_stopping.IsCancellationRequested)
            {
                return;
            }

            var delay = _retryDelays[Math.Min(attempt, _retryDelays.Length - 1)];
            _readiness.Set(BrowserState.Failed);
            _logger.LogError("Playwright browser install attempt {Attempt} ended without a usable browser; retrying in {Delay}. /play and /v2 will fail until one is installed.", attempt + 1, delay);
            if (_stopping.Token.WaitHandle.WaitOne(delay))
            {
                return;
            }
        }
    }

    /// <summary>
    /// Returns at once. When a download is running, kills the Playwright driver processes that appeared since
    /// start and removes the <c>__dirlock</c> they held, so the next start does not wait out a stale lock.
    /// </summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        var wasInstalling = _readiness.IsInstalling;
        _stopping.Cancel();
        if (wasInstalling)
        {
            var baseline = Volatile.Read(ref _baseline);
            var ours = _listDrivers().Where(p => !baseline.Contains(p)).ToList();
            if (ours.Count == 0)
            {
                // The silent case of issue 39: a download was running, yet no process was found to end.
                _logger.LogWarning("Stopping during the Playwright browser download, but no install driver process was found to end ({Known} process(es) were already running at the start of this attempt).", baseline.Count);
            }

            foreach (var id in ours)
            {
                _logger.LogInformation("Stopping the Playwright install driver (pid {Pid}).", id.Pid);
                _kill(id);
            }

            try
            {
                var dirLock = Path.Combine(_browsersPath, "__dirlock");
                if (Directory.Exists(dirLock))
                {
                    Directory.Delete(dirLock, recursive: true);
                }
                else if (File.Exists(dirLock))
                {
                    File.Delete(dirLock);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the Playwright install lock.");
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>This host's Playwright driver folder: <c>PLAYWRIGHT_DRIVER_SEARCH_PATH</c>, else <c>.playwright</c> beside the app.</summary>
    internal static string DriverRoot()
    {
        var configured = Environment.GetEnvironmentVariable("PLAYWRIGHT_DRIVER_SEARCH_PATH");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? Path.Combine(AppContext.BaseDirectory, ".playwright") : configured);
    }

    /// <summary>True when <paramref name="executable"/> lies inside <paramref name="root"/> (full-path prefix at a directory boundary).</summary>
    internal static bool IsUnderDriverRoot(string executable, string root)
    {
        var prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(executable).StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// The processes a download may be running in: node processes started from this host's driver folder, plus, on
    /// Linux, every node process below this one. The second set does not depend on how the executable path
    /// reads back (a symlinked install folder, the snap's mount), which is how a Linux stop found no driver to kill (issue 39).
    /// The rule is deliberately "every node process below this one that was not there when the attempt started", not only
    /// the installer's: narrowing by command line would depend on the same Linux reads that failed in issue 39, and a stop
    /// takes the whole service down anyway. A process outside this one's tree is never touched. Accepted consequence: a node
    /// process the service itself starts during the download (for example a Playwright driver for a /play) also ends on a stop;
    /// the service is exiting and would drop it. Pinned by <c>StopAsync_AlsoEndsAnyNewNodeChildOfTheService_ButNeverOneOutsideItsOwnTree</c>.
    /// Requiring the exe path under the driver folder was rejected: that path read-back is what failed in issue 39.
    /// <paramref name="warn"/> gets one line when <c>/proc</c> cannot be read or holds lines that do not parse.
    /// </summary>
    internal static IReadOnlyCollection<ProcessId> ListInstallProcesses(string driverRoot, string processName = "node", Action<string>? warn = null)
    {
        var ids = new HashSet<ProcessId>(ListPlaywrightDrivers(driverRoot));
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var (table, unparsed) = ReadLinuxProcessTable();
                if (unparsed > 0 || table.Count == 0)
                {
                    warn?.Invoke($"Reading /proc for the Playwright install driver: {table.Count} process(es) read, {unparsed} line(s) could not be parsed.");
                }

                var named = NameDescendants(Environment.ProcessId, table, pid => ReadImageName("/proc/" + pid));
                ids.UnionWith(DescendantsNamed(Environment.ProcessId, processName, named));
            }
            catch (Exception ex)
            {
                warn?.Invoke("Could not read /proc to find the Playwright install driver: " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        return ids;
    }

    /// <summary>One process as <c>/proc</c> reports it; <paramref name="Start"/> is its <c>starttime</c> (0 when not read).</summary>
    internal readonly record struct ProcessEntry(int Pid, int ParentPid, string Name, long Start = 0);

    /// <summary>Processes below <paramref name="rootPid"/> (children, grandchildren, ...) whose process name is <paramref name="name"/>.</summary>
    internal static IReadOnlyCollection<ProcessId> DescendantsNamed(int rootPid, string name, IEnumerable<ProcessEntry> table)
    {
        var all = table.ToList();
        var below = new HashSet<int> { rootPid };
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var entry in all)
            {
                if (below.Contains(entry.ParentPid) && below.Add(entry.Pid))
                {
                    grew = true;
                }
            }
        }

        return [.. all.Where(e => e.Pid != rootPid && below.Contains(e.Pid) && string.Equals(e.Name, name, StringComparison.Ordinal)).Select(e => new ProcessId(e.Pid, e.Start))];
    }

    /// <summary>Parses one <c>/proc/&lt;pid&gt;/stat</c> line: <c>pid (name) state ppid ... starttime</c>, where the name may hold spaces and brackets.</summary>
    internal static bool TryParseStat(string line, out ProcessEntry entry)
    {
        entry = default;
        var open = line.IndexOf('(');
        var close = line.LastIndexOf(')');
        if (open <= 0 || close < open || !int.TryParse(line.AsSpan(0, open).Trim(), out var pid))
        {
            return false;
        }

        var rest = line[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rest.Length < 2 || !int.TryParse(rest[1], out var parent))
        {
            return false;
        }

        // starttime is field 22 of the line, which is rest[19] (rest starts at field 3).
        long start = 0;
        if (rest.Length > 19 && !long.TryParse(rest[19], out start))
        {
            return false;
        }

        entry = new ProcessEntry(pid, parent, line[(open + 1)..close], start);
        return true;
    }

    private static (List<ProcessEntry> Table, int Unparsed) ReadLinuxProcessTable()
    {
        var table = new List<ProcessEntry>();
        var unparsed = 0;
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out _))
            {
                continue;
            }

            string line;
            try
            {
                line = File.ReadAllText(Path.Combine(dir, "stat"));
            }
            catch (Exception)
            {
                continue; // exited meanwhile
            }

            if (TryParseStat(line, out var entry))
            {
                table.Add(entry);
            }
            else
            {
                unparsed++;
            }
        }

        return (table, unparsed);
    }

    /// <summary>
    /// The processes below <paramref name="rootPid"/> with their program name in place of the <c>comm</c> (<paramref name="readImage"/>
    /// returns null when it cannot tell, and the comm stays). Only descendants are looked up, so the exe and cmdline of other
    /// users' processes are never read.
    /// </summary>
    internal static IReadOnlyList<ProcessEntry> NameDescendants(int rootPid, IEnumerable<ProcessEntry> table, Func<int, string?> readImage)
    {
        var all = table.ToList();
        var below = new HashSet<int> { rootPid };
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var entry in all)
            {
                if (below.Contains(entry.ParentPid) && below.Add(entry.Pid))
                {
                    grew = true;
                }
            }
        }

        return [.. all.Where(e => e.Pid != rootPid && below.Contains(e.Pid)).Select(e => e with { Name = readImage(e.Pid) ?? e.Name })];
    }

    /// <summary>
    /// The program a Linux process runs, by file name: the <c>exe</c> link, else the first word of <c>cmdline</c>; null when neither reads.
    /// The <c>comm</c> of <c>/proc/&lt;pid&gt;/stat</c> is not the program: the Node 24 that Playwright bundles reports its main thread
    /// as <c>MainThread</c>, which is why a stop found no <c>node</c> driver on a real Linux host (issue 39).
    /// </summary>
    internal static string? ReadImageName(string procDir)
    {
        try
        {
            var target = new FileInfo(Path.Combine(procDir, "exe")).LinkTarget;
            if (ImageFileName(target) is { } fromExe)
            {
                return fromExe;
            }
        }
        catch (Exception)
        {
            // Not readable: fall back to the command line.
        }

        try
        {
            var argv0 = File.ReadAllText(Path.Combine(procDir, "cmdline")).Split('\0')[0];
            return ImageFileName(argv0);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The file name of a program path; the <c> (deleted)</c> that Linux appends to a replaced executable is dropped. Null for an empty path.</summary>
    internal static string? ImageFileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        const string deleted = " (deleted)";
        var trimmed = path.EndsWith(deleted, StringComparison.Ordinal) ? path[..^deleted.Length] : path;
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        return name.Length == 0 ? null : name;
    }
    /// <summary>Node processes running from this host's own driver folder: the installer's child, not another Playwright app's.</summary>
    private static IReadOnlyCollection<ProcessId> ListPlaywrightDrivers(string driverRoot)
    {
        var candidates = new List<(int Pid, string? Path, long DotNetStart)>();
        foreach (var process in Process.GetProcessesByName("node"))
        {
            try
            {
                candidates.Add((process.Id, process.MainModule?.FileName, process.StartTime.ToUniversalTime().Ticks));
            }
            catch (Exception)
            {
                // Not ours to inspect (another user, or already gone).
            }
            finally
            {
                process.Dispose();
            }
        }

        return SelectDrivers(candidates, driverRoot, OperatingSystem.IsLinux(), ReadStart);
    }

    /// <summary>
    /// The candidates whose executable lies under <paramref name="driverRoot"/>, each with the start stamp of its platform: on Linux
    /// the <c>/proc</c> <c>starttime</c> (the same source as the descendant lookup and <see cref="ReadStart"/>, so one process is one
    /// identity however it was found), elsewhere the .NET start time.
    /// </summary>
    internal static IReadOnlyCollection<ProcessId> SelectDrivers(
        IEnumerable<(int Pid, string? Path, long DotNetStart)> candidates,
        string driverRoot,
        bool linux,
        Func<int, long?> readStart) =>
        [.. candidates
            .Where(c => c.Path is not null && IsUnderDriverRoot(c.Path, driverRoot))
            .Select(c => new ProcessId(c.Pid, linux ? readStart(c.Pid) ?? 0 : c.DotNetStart))];

    /// <summary>Kills the process tree, but only if the pid still belongs to the process that was listed (a reused pid is left alone).</summary>
    private static void KillTree(ProcessId id)
    {
        try
        {
            if (id.Start != 0 && ReadStart(id.Pid) is { } now && now != id.Start)
            {
                return;
            }

            using var process = Process.GetProcessById(id.Pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch (Exception)
        {
            // Already gone.
        }
    }

    /// <summary>A process start stamp that is stable for the life of the process: <c>starttime</c> from <c>/proc</c> on Linux, else the start time in ticks. Null when unreadable.</summary>
    internal static long? ReadStart(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return TryParseStat(File.ReadAllText("/proc/" + pid + "/stat"), out var entry) ? entry.Start : null;
            }

            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>A process by pid and start stamp, so a reused pid is a different process.</summary>
public readonly record struct ProcessId(int Pid, long Start = 0)
{
    public static implicit operator ProcessId(int pid) => new(pid);
}
public static class BrowserInstallServiceCollectionExtensions
{
    /// <summary>Registers the background browser install, which flips <see cref="BrowserReadiness"/> when it ends.</summary>
    public static IServiceCollection AddBrowserInstall(this IServiceCollection services, string browsersPath, Func<string[], int> install) =>
        services.AddHostedService(sp => new BrowserInstallService(
            browsersPath,
            install,
            sp.GetRequiredService<BrowserReadiness>(),
            sp.GetRequiredService<ILogger<BrowserInstallService>>()));
}
