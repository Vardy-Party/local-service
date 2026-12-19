using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace VardyParty.LocalService.Discovery;

/// <summary>
/// Whether this host takes part in LAN discovery: the UDP replies, the mDNS advertisement and the
/// machine-wide firewall rules that exist for them. <c>Discovery:Enabled</c> (env
/// <c>Discovery__Enabled</c>) defaults to <c>true</c>, so every existing install behaves as before.
/// A second instance on a machine that already runs a service (WSL mirrored networking shares ports
/// and UDP with Windows) sets it to <c>false</c>: HTTP and HTTPS still listen, but it neither answers
/// discovery nor creates or removes the shared firewall rules the other instance relies on.
/// </summary>
internal static class DiscoverySwitch
{
    internal const string EnabledKey = "Discovery:Enabled";

    /// <summary>
    /// True unless the value is a valid <c>false</c> (any case). An empty or unparseable value keeps
    /// discovery on: a typo must not stop a production service from starting. See <see cref="InvalidValue"/>.
    /// </summary>
    public static bool IsEnabled(IConfiguration configuration) =>
        !bool.TryParse(configuration[EnabledKey], out var enabled) || enabled;

    /// <summary>The configured text when it is set but not a boolean, otherwise <c>null</c>.</summary>
    public static string? InvalidValue(IConfiguration configuration)
    {
        var raw = configuration[EnabledKey];
        return string.IsNullOrWhiteSpace(raw) || bool.TryParse(raw, out _) ? null : raw;
    }

    /// <summary>
    /// Registers the firewall rule manager, the UDP reply and the mDNS advertisement, in that order.
    /// With discovery off none of the three runs and the firewall stays untouched.
    /// </summary>
    public static IServiceCollection AddDiscoveryServices(this IServiceCollection services, IConfiguration configuration)
    {
        if (!IsEnabled(configuration))
        {
            services.AddSingleton<IFirewallRuleService, NoFirewallRules>();
            return services;
        }

        services.AddSingleton<FirewallRuleService>();
        services.AddSingleton<IFirewallRuleService>(sp => sp.GetRequiredService<FirewallRuleService>());
        services.AddHostedService(sp => sp.GetRequiredService<FirewallRuleService>());
        services.AddHostedService<UdpDiscoveryService>();
        services.AddHostedService<MdnsAdvertisementService>();
        return services;
    }
}
