namespace VardyParty.LocalService.Compute;

/// <summary>
/// The exit dialled a host through its VPN tunnel and said why that failed. An <c>open-failed</c> without a recognised reason is a plain
/// <see cref="IOException"/>: the exit may never have dialled, so it says nothing about the VPN server.
/// </summary>
internal sealed class VpnDialFailedException(string message, string reason) : IOException(message)
{
    /// <summary>The wire word: <c>dns</c>, <c>refused</c>, <c>timeout</c> or <c>no-route</c>.</summary>
    public string Reason { get; } = reason;
}
