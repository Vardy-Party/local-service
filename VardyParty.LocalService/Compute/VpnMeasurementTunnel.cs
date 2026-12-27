using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VardyParty.LocalService.Compute;

/// <summary>A tunnel to one server, used for measuring only, as a loopback HTTP proxy.</summary>
public interface IVpnMeasurementTunnel : IAsyncDisposable
{
    string ProxyUrl { get; }
}

/// <summary>Starts measurement tunnels.</summary>
public interface IVpnMeasurementTunnels
{
    /// <summary>False when this install cannot run a tunnel of its own.</summary>
    bool Available { get; }

    /// <param name="conf">The stored profile. It holds the private key: never log it.</param>
    Task<IVpnMeasurementTunnel> StartAsync(string conf, VpnRelay relay, CancellationToken cancellationToken);

    /// <summary>Ends and removes what a service that crashed or was killed left behind. Called at start, before any tunnel.</summary>
    void RemoveLeftovers()
    {
    }
}

/// <summary>Removes a dead run's tunnel program and config as the service starts.</summary>
internal sealed class VpnMeasurementLeftovers(IVpnMeasurementTunnels tunnels, ILogger<VpnMeasurementLeftovers> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            tunnels.RemoveLeftovers();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Leftovers of an earlier VPN measurement could not be removed: {Error}", ex.Message);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Runs the <c>wireproxy</c> program for a measurement: the stored profile's key and addresses, with another server as its peer
/// (local-service #94). The program sits beside the service, or where <c>Vpn:Measurement:WireproxyPath</c> says. The config file
/// holds the private key, so it is written beside the sealed profile, where only the service can read, and deleted as soon as the
/// program has started.
/// <para>
/// The program must not outlive the service, or it holds a tunnel on the key with no time limit. On Windows it is put in a job
/// that ends it with the service (<see cref="ChildProcessLifetime"/>). Everywhere its process id and start time are recorded
/// beside the config, and <see cref="RemoveLeftovers"/> ends it at the next start.
/// </para>
/// </summary>
public sealed class WireproxyMeasurementTunnels(string executable, string workDirectory) : IVpnMeasurementTunnels
{
    public const string PathKey = "Vpn:Measurement:WireproxyPath";

    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    private const string Prefix = "measure-";

    /// <summary>How far a process's start time may differ between two reads of it.</summary>
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>Seams for tests: how the program is started, awaited and its config removed.</summary>
    internal Func<ProcessStartInfo, Process?> Launch { get; init; } = Process.Start;

    internal Func<int, Process, CancellationToken, Task> WaitForPort { get; init; } = WaitForPortAsync;

    internal Action<string> DeleteConfig { get; init; } = File.Delete;

    public static string DefaultExecutable() =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "wireproxy.exe" : "wireproxy");

    public bool Available => File.Exists(executable);

    public async Task<IVpnMeasurementTunnel> StartAsync(string conf, VpnRelay relay, CancellationToken cancellationToken)
    {
        var port = FreeLoopbackPort();
        var name = Path.Combine(workDirectory, Prefix + Guid.NewGuid().ToString("N"));
        var configPath = name + ".conf";
        var recordPath = name + ".pid";
        Process? process = null;
        try
        {
            Directory.CreateDirectory(workDirectory);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(configPath, options))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(Config(conf, relay, port)), cancellationToken).ConfigureAwait(false);
            }

            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(configPath);
            process = Launch(start) ?? throw new InvalidOperationException("wireproxy did not start");
            ChildProcessLifetime.EndWithThisProcess(process);
            Record(recordPath, process);
            // Read and dropped so the pipes never fill. It is not logged: it can name what was opened.
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await WaitForPort(port, process, cancellationToken).ConfigureAwait(false);
            // Inside the try: a config that cannot be deleted must not leave the program running with nothing to stop it.
            DeleteConfig(configPath);
            return new Running(process, $"http://127.0.0.1:{port}", recordPath);
        }
        catch
        {
            Stop(process, recordPath);
            TryDelete(configPath, DeleteConfig);
            throw;
        }
    }

    public void RemoveLeftovers()
    {
        if (!Directory.Exists(workDirectory))
        {
            return;
        }

        foreach (var record in Directory.GetFiles(workDirectory, Prefix + "*.pid"))
        {
            EndRecorded(record);
            TryDelete(record, File.Delete);
        }

        foreach (var config in Directory.GetFiles(workDirectory, Prefix + "*.conf"))
        {
            TryDelete(config, File.Delete);
        }
    }

    internal static void Record(string recordPath, Process process)
    {
        try
        {
            File.WriteAllText(recordPath, string.Create(CultureInfo.InvariantCulture, $"{process.Id} {process.StartTime.ToUniversalTime().Ticks}"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // already gone
        }
    }

    /// <summary>Ends the recorded process. The start time must match too: a process id is reused.</summary>
    private static void EndRecorded(string recordPath)
    {
        try
        {
            var parts = File.ReadAllText(recordPath).Split(' ');
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            {
                return;
            }

            using var process = Process.GetProcessById(id);
            if ((process.StartTime.ToUniversalTime() - new DateTime(ticks, DateTimeKind.Utc)).Duration() <= StartTimeTolerance)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception)
        {
            // gone, or not ours to open
        }
    }

    private static void TryDelete(string path, Action<string> delete)
    {
        try
        {
            delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // the next start removes it
        }
    }

    /// <summary>
    /// The wireproxy config: from the profile only the interface's key, addresses, DNS and MTU (no scripts or routes), and
    /// <paramref name="relay"/> as the one peer.
    /// </summary>
    internal static string Config(string conf, VpnRelay relay, int proxyPort)
    {
        var config = new StringBuilder("[Interface]\n");
        var inInterface = false;
        foreach (var raw in conf.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inInterface = line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            var split = line.IndexOf('=');
            if (inInterface && split > 0 && line[..split].Trim().ToLowerInvariant() is "privatekey" or "address" or "dns" or "mtu")
            {
                config.Append(line).Append('\n');
            }
        }

        config.Append("\n[Peer]\n")
            .Append("PublicKey = ").Append(relay.PublicKey).Append('\n')
            .Append("AllowedIPs = 0.0.0.0/0,::/0\n")
            .Append("Endpoint = ").Append(relay.Endpoint).Append('\n')
            .Append("\n[http]\n")
            .Append("BindAddress = 127.0.0.1:").Append(proxyPort).Append('\n');
        return config.ToString();
    }

    private static int FreeLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    internal static async Task WaitForPortAsync(int port, Process process, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < StartTimeout)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"wireproxy exited with code {process.ExitCode}");
            }

            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port, cancellationToken).ConfigureAwait(false);
                if (!process.HasExited)
                {
                    return;
                }

                // Something else holds the port: the next pass reports the exit.
            }
            catch (SocketException)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException("wireproxy did not open its proxy port");
    }

    private static void Stop(Process? process, string recordPath)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }

            if (process.HasExited)
            {
                TryDelete(recordPath, File.Delete);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
            TryDelete(recordPath, File.Delete);
        }

        process.Dispose();
    }

    private sealed class Running(Process process, string proxyUrl, string recordPath) : IVpnMeasurementTunnel
    {
        public string ProxyUrl => proxyUrl;

        public ValueTask DisposeAsync()
        {
            Stop(process, recordPath);
            return ValueTask.CompletedTask;
        }
    }
}
