namespace VardyParty.LocalService.Compute;

/// <summary>What one VPN server has done since LocalService started.</summary>
/// <param name="Server">The profile's Endpoint: which server the exit leaves from. Never the account's device name.</param>
/// <param name="Resolves">Stream resolves that ran through this server.</param>
/// <param name="Resolved">Of those, how many returned a stream.</param>
/// <param name="BlockedHosts">
/// Hosts this server has never opened that another server has, so the server is at fault and not the site.
/// At most <see cref="VpnExitScoreBoard.MaxBlockedHosts"/>, those with the most failures first.
/// </param>
public sealed record VpnExitScore(string Server, int Resolves, int Resolved, IReadOnlyList<string> BlockedHosts);

/// <summary>
/// Passive per-exit scoring (local-service #92, step 1): counts what real requests did through each VPN server. It sends no traffic
/// of its own and nothing acts on it yet. Held in memory, so it starts empty with the service.
/// The server is the one stored when the request started: if the exit owner switches profile while that request is running,
/// its later opens and its result are still credited to the starting server.
/// </summary>
public sealed class VpnExitScoreBoard
{
    /// <summary>One lost connection is noise: a host counts against a server only after this many failures and no success.</summary>
    public const int BlockedAfterFailures = 3;

    /// <summary>Pages choose the host names, so each server keeps only this many. A new one then drops the one recorded longest ago.</summary>
    public const int MaxHostsPerServer = 500;

    /// <summary>The most blocked hosts reported for one server.</summary>
    public const int MaxBlockedHosts = 30;

    private readonly object _gate = new();
    private readonly Dictionary<string, Exit> _exits = new(StringComparer.OrdinalIgnoreCase);
    private long _recorded;

    public void RecordResolve(string? server, bool resolved)
    {
        if (string.IsNullOrWhiteSpace(server))
        {
            return;
        }

        lock (_gate)
        {
            var exit = ExitFor(server);
            exit.Resolves++;
            if (resolved)
            {
                exit.Resolved++;
            }
        }
    }

    public void RecordOpen(string? server, string host, bool opened)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(host))
        {
            return;
        }

        lock (_gate)
        {
            var hosts = ExitFor(server).Hosts;
            if (!hosts.TryGetValue(host, out var counts) && hosts.Count >= MaxHostsPerServer)
            {
                hosts.Remove(hosts.MinBy(entry => entry.Value.LastRecorded).Key);
            }

            counts = counts with { LastRecorded = ++_recorded };
            hosts[host] = opened ? counts with { Opened = counts.Opened + 1 } : counts with { Failed = counts.Failed + 1 };
        }
    }

    public IReadOnlyList<VpnExitScore> Snapshot()
    {
        lock (_gate)
        {
            return _exits
                .Select(exit => new VpnExitScore(exit.Key, exit.Value.Resolves, exit.Value.Resolved, BlockedUnlocked(exit.Value)))
                .OrderBy(score => score.Server, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    // A host that no server has opened is down (or an ad host that never resolves), so it is not listed.
    private List<string> BlockedUnlocked(Exit exit) => exit.Hosts
        .Where(host => host.Value.Opened == 0 && host.Value.Failed >= BlockedAfterFailures)
        .Where(host => _exits.Values.Any(other => other.Hosts.TryGetValue(host.Key, out var counts) && counts.Opened > 0))
        .OrderByDescending(host => host.Value.Failed)
        .ThenBy(host => host.Key, StringComparer.OrdinalIgnoreCase)
        .Take(MaxBlockedHosts)
        .Select(host => host.Key)
        .ToList();

    private Exit ExitFor(string server)
    {
        if (!_exits.TryGetValue(server, out var exit))
        {
            _exits[server] = exit = new Exit();
        }

        return exit;
    }

    private sealed class Exit
    {
        public int Resolves;
        public int Resolved;
        public Dictionary<string, (int Opened, int Failed, long LastRecorded)> Hosts { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
