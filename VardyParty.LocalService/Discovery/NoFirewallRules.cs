namespace VardyParty.LocalService.Discovery;

/// <summary>Firewall rules are never touched by a conformance host.</summary>
public sealed class NoFirewallRules : IFirewallRuleService
{
    public Task EnsureUdpDiscoveryRuleAsync(int udpPort, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task RemoveUdpDiscoveryRuleAsync(int udpPort, CancellationToken cancellationToken) => Task.CompletedTask;
}
