using System.Diagnostics;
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
}

/// <summary>
/// Runs the <c>wireproxy</c> program for a measurement: the stored profile's key and addresses, with another server as its peer
/// (local-service #94). The program sits beside the service, or where <c>Vpn:Measurement:WireproxyPath</c> says. The config file
/// holds the private key, so it is written beside the sealed profile, where only the service can read, and deleted as soon as the
/// program has started.
/// </summary>
public sealed class WireproxyMeasurementTunnels(string executable, string workDirectory) : IVpnMeasurementTunnels
{
    public const string PathKey = "Vpn:Measurement:WireproxyPath";

    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

    public static string DefaultExecutable() =>
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "wireproxy.exe" : "wireproxy");

    public bool Available => File.Exists(executable);

    public async Task<IVpnMeasurementTunnel> StartAsync(string conf, VpnRelay relay, CancellationToken cancellationToken)
    {
        var port = FreeLoopbackPort();
        var configPath = Path.Combine(workDirectory, $"measure-{Guid.NewGuid():N}.conf");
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
            process = Process.Start(start) ?? throw new InvalidOperationException("wireproxy did not start");
            // Read and dropped so the pipes never fill. It is not logged: it can name what was opened.
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await WaitForPortAsync(port, process, cancellationToken).ConfigureAwait(false);
            return new Running(process, $"http://127.0.0.1:{port}");
        }
        catch
        {
            Stop(process);
            throw;
        }
        finally
        {
            File.Delete(configPath);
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

    private static async Task WaitForPortAsync(int port, Process process, CancellationToken cancellationToken)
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
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new TimeoutException("wireproxy did not open its proxy port");
    }

    private static void Stop(Process? process)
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
        }
        catch (InvalidOperationException)
        {
            // already gone
        }

        process.Dispose();
    }

    private sealed class Running(Process process, string proxyUrl) : IVpnMeasurementTunnel
    {
        public string ProxyUrl => proxyUrl;

        public ValueTask DisposeAsync()
        {
            Stop(process);
            return ValueTask.CompletedTask;
        }
    }
}
