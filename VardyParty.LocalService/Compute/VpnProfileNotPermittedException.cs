namespace VardyParty.LocalService.Compute;

/// <summary>
/// The VPN profile is sealed to the local-service account and this process is not it
/// (running from source, or under a user). Endpoints map this one type to a named 403.
/// </summary>
public sealed class VpnProfileNotPermittedException : InvalidOperationException
{
    public const string DefaultMessage = "VPN profile can only be stored by the local-service account.";

    public VpnProfileNotPermittedException()
        : base(DefaultMessage)
    {
    }
}
