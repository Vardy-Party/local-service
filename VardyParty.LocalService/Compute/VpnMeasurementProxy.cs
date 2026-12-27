using System.Net.Sockets;
using System.Text;

namespace VardyParty.LocalService.Compute;

/// <summary>
/// Puts a measurement tunnel behind the same loopback proxy the live exit is used through, so every server is measured under the
/// same host and port rules (local-service #94). Every host is opened through the tunnel: nothing is left to the direct network.
/// </summary>
internal static class VpnMeasurementProxy
{
    private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(20);

    private const int MaxHeader = 8 * 1024;

    public static PopConnectProxy Over(string tunnelProxyUrl)
    {
        var tunnel = new Uri(tunnelProxyUrl);
        Task<Stream> Open(string host, int port, CancellationToken cancellationToken) => ConnectAsync(tunnel, host, port, cancellationToken);
        return new PopConnectProxy(Open, Open);
    }

    private static async Task<Stream> ConnectAsync(Uri tunnel, string host, int port, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(OpenTimeout);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(tunnel.Host, tunnel.Port, limit.Token).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var request = Encoding.ASCII.GetBytes($"CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n");
            await stream.WriteAsync(request, limit.Token).ConfigureAwait(false);

            // A byte at a time: what follows the header belongs to the far end.
            var header = new StringBuilder();
            var next = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (header.Length >= MaxHeader || await stream.ReadAsync(next, limit.Token).ConfigureAwait(false) == 0)
                {
                    throw new IOException("the tunnel's proxy did not answer CONNECT");
                }

                header.Append((char)next[0]);
            }

            var status = header.ToString().Split(' ');
            if (status.Length < 2 || status[1] != "200")
            {
                throw new IOException("the tunnel's proxy refused CONNECT");
            }

            return stream;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
