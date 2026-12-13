namespace VardyParty.LocalService.Compute;

/// <summary>
/// Drives <see cref="VpnSession.SweepStaleClaim"/> on a timer so a claim whose owner
/// was seen and then lost is released without any reader having to trigger it.
/// Reads of the VPN state never release anything themselves. Each tick is a no-op
/// (no store read or unseal) while no owner has been seen for the current claim.
/// The interval is well inside <see cref="VpnSession.OwnerGoneGrace"/>, so a release
/// still happens shortly after 30s, at most one interval later.
/// </summary>
public sealed class VpnClaimSweeper(VpnSession session, ILogger<VpnClaimSweeper> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    session.SweepStaleClaim();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // SweepStaleClaim guards the release save itself; this is the last line of defence
                    // so one bad read cannot stop the sweep for the life of the process.
                    logger.LogError(ex, "VPN stale-claim sweep failed; will retry");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Host is stopping.
        }
    }
}