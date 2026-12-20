using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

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
public static class FirewallManagementSwitch
{
    public const string ManageKey = "Discovery:ManageFirewallRules";
    public const string LegacyManageKey = "Discovery:ManageWindowsFirewallRules";

    internal const string PortsText = "HTTP 5019-5573 (the HTTPS port is in this range) and UDP 40129-40189";

    /// <summary>
    /// The new key if it is a valid boolean, else the legacy key if it is, else <c>true</c>. A malformed value
    /// never throws (a typo must not stop a service from starting); see <see cref="InvalidValue"/>.
    /// </summary>
    public static bool IsManaged(IConfiguration configuration) =>
        bool.TryParse(configuration[ManageKey], out var current) ? current
        : bool.TryParse(configuration[LegacyManageKey], out var legacy) ? legacy
        : true;

    /// <summary>The first configured value that is set but not a boolean, as <c>(key, text)</c>, otherwise <c>null</c>.</summary>
    public static (string Key, string Value)? InvalidValue(IConfiguration configuration)
    {
        foreach (var key in new[] { ManageKey, LegacyManageKey })
        {
            var raw = configuration[key];
            if (!string.IsNullOrWhiteSpace(raw) && !bool.TryParse(raw, out _))
            {
                return (key, raw);
            }
        }

        return null;
    }

    public static FirewallStartupNote StartupNote(IConfiguration configuration)
    {
        if (!DiscoverySwitch.IsEnabled(configuration))
        {
            return FirewallStartupNote.DiscoveryOff;
        }

        return IsManaged(configuration) ? FirewallStartupNote.RulesWillBeCreated : FirewallStartupNote.ManagementOff;
    }

    /// <summary>The lines logged for <paramref name="note"/>: the level and the exact text. Exhaustive on purpose.</summary>
    public static IReadOnlyList<(LogLevel Level, string Text)> StartupLines(FirewallStartupNote note, bool windows, int httpPort) => note switch
    {
        FirewallStartupNote.RulesWillBeCreated when windows =>
        [
            (LogLevel.Information, "ℹ Firewall rules will be created for both 'Private' and 'Public' network profiles to ensure LAN discovery."),
            (LogLevel.Information, "ℹ If clients still cannot discover this service, check: (1) Firewall rules exist in Windows Defender, (2) Network is not in 'Public' profile, (3) UDP/TCP ports are not blocked by corporate policies."),
        ],
        FirewallStartupNote.RulesWillBeCreated =>
        [
            (LogLevel.Information, $"ℹ Firewall rules for {PortsText} will be created with whichever of ufw, firewall-cmd, iptables or pfctl this OS has, to ensure LAN discovery."),
            (LogLevel.Information, "ℹ If clients still cannot discover this service, check: (1) the firewall rules exist, (2) UDP/TCP ports are not blocked by network policy."),
        ],
        FirewallStartupNote.ManagementOff =>
        [
            (LogLevel.Information, $"ℹ Firewall management is off ({ManageKey}=false): this service creates no firewall rules. Making {PortsText} reachable on the LAN is the operator's job."),
        ],
        FirewallStartupNote.DiscoveryOff =>
        [
            (LogLevel.Warning, $"Discovery is off ({DiscoverySwitch.EnabledKey}=false): no UDP replies, no mDNS advertisement and no firewall rule changes. Clients must be given this address ({httpPort})."),
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(note), note, null),
    };

    /// <summary>Logs the firewall line(s) the current settings make true, and a warning for a malformed management value.</summary>
    public static void LogStartup(ILogger logger, IConfiguration configuration, int httpPort, bool windows)
    {
        if (InvalidValue(configuration) is { } invalid)
        {
            logger.LogWarning("{Key}='{Value}' is not true or false; it is ignored (default is true).", invalid.Key, invalid.Value);
        }

        foreach (var (level, text) in StartupLines(StartupNote(configuration), windows, httpPort))
        {
            logger.Log(level, "{Message}", text);
        }
    }
}
