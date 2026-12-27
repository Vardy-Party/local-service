namespace VardyParty.LocalService.Compute;

/// <summary>A link that resolved not long ago, used to try another VPN server.</summary>
public sealed record VpnExitSample(string Url, string? Stream);

/// <summary>
/// The <c>/play</c> links that recently returned a stream, one per site (local-service #94). Links die when their match ends, so
/// old ones are dropped. Held in memory only and never logged.
/// </summary>
public sealed class VpnExitSamples(TimeProvider? time = null)
{
    public const int MaxSites = 12;

    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(6);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, (VpnExitSample Sample, DateTimeOffset At, long Order)> _bySite = new(StringComparer.OrdinalIgnoreCase);
    private long _order;

    public void Record(string url, string? stream)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
        {
            return;
        }

        lock (_gate)
        {
            _bySite[uri.Host] = (new VpnExitSample(url, stream), _time.GetUtcNow(), ++_order);
            while (_bySite.Count > MaxSites)
            {
                _bySite.Remove(_bySite.MinBy(entry => entry.Value.Order).Key);
            }
        }
    }

    /// <summary>The samples still young enough to use, newest first.</summary>
    public IReadOnlyList<VpnExitSample> Take()
    {
        var oldest = _time.GetUtcNow() - MaxAge;
        lock (_gate)
        {
            return _bySite.Values
                .Where(entry => entry.At >= oldest)
                .OrderByDescending(entry => entry.Order)
                .Select(entry => entry.Sample)
                .ToList();
        }
    }
}
