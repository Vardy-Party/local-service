using Microsoft.Extensions.Configuration;

namespace VardyParty.LocalService.Discovery;

/// <summary>What the startup log tells the operator about firewall rules, so the line is always true.</summary>
public enum FirewallStartupNote
{
    /// <summary>Discovery is on and rule management is on: the service creates the rules.</summary>
    RulesWillBeCreated,

    /// <summary>Discovery is on but <c>Discovery:ManageFirewallRules=false</c>: the operator owns the rules.</summary>
    ManagementOff,

    /// <summary>Discovery is off: no rules are created or removed.</summary>
    DiscoveryOff,
}

/// <summary>
/// <c>Discovery:ManageFirewallRules</c> (legacy <c>Discovery:ManageWindowsFirewallRules</c>), default <c>true</c>.
/// One reading of the setting shared by <c>FirewallRuleService</c> and the startup log.
/// </summary>
internal static class FirewallManagementSwitch
{
    internal const string ManageKey = "Discovery:ManageFirewallRules";
    internal const string LegacyManageKey = "Discovery:ManageWindowsFirewallRules";

    public static bool IsManaged(IConfiguration configuration) =>
        configuration.GetValue<bool?>(ManageKey)
        ?? configuration.GetValue(LegacyManageKey, true);

    public static FirewallStartupNote StartupNote(IConfiguration configuration)
    {
        if (!DiscoverySwitch.IsEnabled(configuration))
        {
            return FirewallStartupNote.DiscoveryOff;
        }

        return IsManaged(configuration) ? FirewallStartupNote.RulesWillBeCreated : FirewallStartupNote.ManagementOff;
    }
}
