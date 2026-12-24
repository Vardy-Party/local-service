using System.Net;
using System.Net.Sockets;

namespace VardyParty.LocalService.Compute;

/// <summary>Where an exit device says its proxy listens: what watching devices are handed.</summary>
public readonly record struct VpnExitEndpoint(string Host, int Port);

/// <summary>
/// Can this host open a TCP connection to an exit's proxy? Asked before the exit is marked ready, so watchers are not handed an
/// address they cannot connect to (local-service #78). When the service runs on the exit device itself the connection never
/// crosses that device's firewall, so a blocked port is not detected.
/// </summary>
public interface IVpnExitReachabilityProbe
{
    Task<bool> CanConnectAsync(VpnExitEndpoint exit, CancellationToken cancellationToken);
}

public sealed class TcpVpnExitReachabilityProbe(TimeSpan? timeout = null) : IVpnExitReachabilityProbe
{
    public const string UnreachableError =
        "Other devices cannot reach this exit. Check the firewall on the exit device. "
        + "On Windows, the app's firewall rule does not cover a network set to Public: set the network to Private.";

    /// <summary>A firewall that drops the connection never answers, so the wait is bounded. A LAN peer answers well inside it.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    private readonly TimeSpan _timeout = timeout ?? DefaultTimeout;

    public async Task<bool> CanConnectAsync(VpnExitEndpoint exit, CancellationToken cancellationToken)
    {
        if (!IPAddress.TryParse(exit.Host, out var address))
        {
            return false;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(_timeout);
        try
        {
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, exit.Port, limit.Token).ConfigureAwait(false);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}
