using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VardyParty.LocalService.Discovery;

namespace VardyParty.LocalService.Tests;

public sealed class DiscoverySwitchTests
{
    private static IConfiguration BuildConfiguration(string? enabled)
    {
        var values = new Dictionary<string, string?>();
        if (enabled is not null)
        {
            values[DiscoverySwitch.EnabledKey] = enabled;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static List<Type?> HostedServiceTypes(IServiceCollection services) =>
        services.Where(d => d.ServiceType == typeof(IHostedService)).Select(d => d.ImplementationType).ToList();

    [Fact]
    public void IsEnabled_DefaultsToTrueWhenUnset()
    {
        // Arrange
        var configuration = BuildConfiguration(null);

        // Act
        var enabled = DiscoverySwitch.IsEnabled(configuration);

        // Assert
        Assert.True(enabled);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("off", true)]
    [InlineData("0", true)]
    [InlineData("no", true)]
    public void IsEnabled_ParsesBooleansAnyCaseAndKeepsDiscoveryOnForAnythingElse(string value, bool expected)
    {
        // Arrange
        var configuration = BuildConfiguration(value);

        // Act
        var enabled = DiscoverySwitch.IsEnabled(configuration);

        // Assert
        Assert.Equal(expected, enabled);
    }

    [Theory]
    [InlineData("off", "off")]
    [InlineData("0", "0")]
    [InlineData("false", null)]
    [InlineData("True", null)]
    [InlineData("", null)]
    public void InvalidValue_ReportsOnlyTextThatIsNotABoolean(string value, string? expected)
    {
        // Arrange
        var configuration = BuildConfiguration(value);

        // Act
        var invalid = DiscoverySwitch.InvalidValue(configuration);

        // Assert
        Assert.Equal(expected, invalid);
    }

    [Fact]
    public void IsEnabled_ReadsTheDoubleUnderscoreEnvironmentForm()
    {
        // Arrange
        var variable = "Discovery__Enabled";
        var previous = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "false");
        try
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();

            // Act
            var enabled = DiscoverySwitch.IsEnabled(configuration);

            // Assert
            Assert.False(enabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public void AddDiscoveryServices_WhenUnset_RegistersFirewallUdpAndMdnsInOrder()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = BuildConfiguration(null);

        // Act
        services.AddDiscoveryServices(configuration);

        // Assert
        var registered = HostedServiceTypes(services);
        Assert.Equal(3, registered.Count);
        Assert.Null(registered[0]); // FirewallRuleService is registered through a factory
        Assert.Equal(typeof(UdpDiscoveryService), registered[1]);
        Assert.Equal(typeof(MdnsAdvertisementService), registered[2]);
        Assert.Contains(services, d => d.ServiceType == typeof(FirewallRuleService));
    }

    [Fact]
    public void AddDiscoveryServices_WhenDisabled_RegistersNoHostedServiceAndNoRealFirewallManager()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = BuildConfiguration("false");

        // Act
        services.AddDiscoveryServices(configuration);

        // Assert
        Assert.Empty(HostedServiceTypes(services));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(FirewallRuleService));
        var firewall = Assert.Single(services, d => d.ServiceType == typeof(IFirewallRuleService));
        Assert.Equal(typeof(NoFirewallRules), firewall.ImplementationType);
    }
}
