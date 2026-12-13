using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace VardyParty.LocalService.StreamProbe;

/// <summary>
/// --vpn-conf: a real WireGuard tunnel through a wireproxy executable the developer supplies with --wireproxy,
/// exposed as a local HTTP CONNECT proxy. The profile is read here, copied to a temporary config (owner-only on
/// Unix) that is deleted when the run ends, and never printed.
/// </summary>
internal sealed class ProbeTunnel : IDisposable
{
    private Process? _process;
    private string? _configPath;

    public string? Proxy { get; private set; }

    public static async Task<ProbeTunnel> StartAsync(ProbeOptions options, CancellationToken cancellationToken)
    {
        var tunnel = new ProbeTunnel { Proxy = options.Proxy };
        if (options.VpnConf is null)
        {
            return tunnel;
        }

        try
        {
            var port = FreeLoopbackPort();
            var conf = await File.ReadAllTextAsync(options.VpnConf, cancellationToken);
            tunnel._configPath = Path.Combine(Path.GetTempPath(), $"streamprobe-{Guid.NewGuid():N}.conf");
            await using (var stream = new FileStream(
                tunnel._configPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await using (var writer = new StreamWriter(stream))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(tunnel._configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                await writer.WriteAsync(conf.TrimEnd() + $"\n\n[http]\nBindAddress = 127.0.0.1:{port}\n");
            }

            var psi = new ProcessStartInfo(options.Wireproxy!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(tunnel._configPath);
            tunnel._process = Process.Start(psi) ?? throw new InvalidOperationException("wireproxy did not start");
            // Drain output so the pipe never blocks; it is not printed (it can name the endpoint).
            tunnel._process.OutputDataReceived += static (_, _) => { };
            tunnel._process.ErrorDataReceived += static (_, _) => { };
            tunnel._process.BeginOutputReadLine();
            tunnel._process.BeginErrorReadLine();

            await WaitForPortAsync(port, tunnel._process, cancellationToken);
            tunnel.Proxy = new ProxyAddress("127.0.0.1", port).Url;
            ProbeConsole.Line($"tunnel up: proxy {tunnel.Proxy}");
            return tunnel;
        }
        catch
        {
            // A half-started tunnel must not leave wireproxy running behind a failed run.
            tunnel.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // already gone
        }

        _process?.Dispose();
        if (_configPath is not null)
        {
            try
            {
                File.Delete(_configPath);
            }
            catch (IOException)
            {
                // best effort
            }
        }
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
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"wireproxy exited with code {process.ExitCode}");
            }

            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(250, cancellationToken);
            }
        }

        throw new TimeoutException("wireproxy did not open its proxy port in 20s");
    }
}
