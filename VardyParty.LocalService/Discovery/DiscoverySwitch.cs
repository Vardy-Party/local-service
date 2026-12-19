using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace VardyParty.LocalService.Discovery;

/// <summary>
/// Whether this host answers LAN discovery (UDP replies and the mDNS advertisement).
/// <c>Discovery:Enabled</c> (env <c>Discovery__Enabled</c>) defaults to <c>true</c>, so every
/// existing install keeps today's behaviour. A test instance that must not answer for another
/// service on the same machine (WSL mirrored networking shares ports and UDP with Windows) sets
/// it to <c>false</c>; HTTP and HTTPS still listen, only discovery is off.
/// </summary>
internal static class DiscoverySwitch
{
    internal const string EnabledKey = "Discovery:Enabled";

    public static bool IsEnabled(IConfiguration configuration) =>
        configuration.GetValue(EnabledKey, true);

    /// <summary>Registers the UDP reply and mDNS advertisement services unless discovery is switched off.</summary>
    public static IServiceCollection AddDiscoveryResponders(this IServiceCollection services, IConfiguration configuration)
    {
        if (IsEnabled(configuration))
        {
            services.AddHostedService<UdpDiscoveryService>();
            services.AddHostedService<MdnsAdvertisementService>();
        }

        return services;
    }
}
