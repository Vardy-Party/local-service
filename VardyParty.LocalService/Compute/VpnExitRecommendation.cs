namespace VardyParty.LocalService.Compute;

/// <summary>
/// What one server did with the sample: of <see cref="Tried"/> links, how many gave a playlist that could be read through it.
/// <see cref="Tried"/> is 0 for a server that was not measured because no tunnel to it started.
/// </summary>
public sealed record VpnExitResult(VpnRelay Relay, int Readable, int Tried);

/// <summary>Why a server is recommended.</summary>
public static class VpnRecommendationReasons
{
    /// <summary>No server read a single playlist, so there is nothing to choose between: stay.</summary>
    public const string NoneReadable = "none-readable";

    /// <summary>The current server reads enough of what the best one reads: stay, so the choice does not flap.</summary>
    public const string CurrentIsGoodEnough = "current-good-enough";

    /// <summary>Another server reads clearly more.</summary>
    public const string Better = "better";
}

/// <summary>The server to use, and whether that is a change.</summary>
public sealed record VpnExitRecommendation(VpnRelay Relay, bool Change, string Reason)
{
    /// <summary>The current server is left only when it reads fewer than this share of what the best one reads.</summary>
    public const double KeepCurrentShare = 0.7;

    /// <summary><paramref name="others"/> are in order of nearness, so a tie goes to the nearer server.</summary>
    public static VpnExitRecommendation Choose(VpnExitResult current, IReadOnlyList<VpnExitResult> others)
    {
        VpnExitResult best = current;
        foreach (var other in others)
        {
            if (other.Readable > best.Readable)
            {
                best = other;
            }
        }

        if (best.Readable == 0)
        {
            return new VpnExitRecommendation(current.Relay, false, VpnRecommendationReasons.NoneReadable);
        }

        return current.Readable >= KeepCurrentShare * best.Readable
            ? new VpnExitRecommendation(current.Relay, false, VpnRecommendationReasons.CurrentIsGoodEnough)
            : new VpnExitRecommendation(best.Relay, true, VpnRecommendationReasons.Better);
    }
}
