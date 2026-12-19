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
    [InlineData("false", false)]
    public void IsEnabled_HonoursConfiguredValue(string value, bool expected)
    {
        // Arrange
        var configuration = BuildConfiguration(value);

        // Act
        var enabled = DiscoverySwitch.IsEnabled(configuration);

        // Assert
        Assert.Equal(expected, enabled);
    }

    [Fact]
    public void AddDiscoveryResponders_WhenUnset_RegistersUdpAndMdns()
    {
        // Arrange
        var services = new ServiceCollection();
        var configuration = BuildConfiguration(null);

        // Act
        services.AddDiscoveryResponders(configuration);

        // Assert
        var registered = HostedServiceTypes(services);
        Assert.Contains(typeof(UdpDiscoveryService), registered);
        Assert.Contains(typeof(MdnsAdvertisementService), registered);
    }

    [Fact]
    public void AddDiscoveryResponders_WhenDisabled_RegistersNeitherResponder()
    {
        // Arrange
        var services = new ServiceCollection();
        var unrelated = Guid.NewGuid().ToString("N");
        services.AddSingleton(unrelated);
        var configuration = BuildConfiguration("false");

        // Act
        services.AddDiscoveryResponders(configuration);

        // Assert
        Assert.Empty(HostedServiceTypes(services));
        Assert.Contains(services, d => d.ServiceType == typeof(string));
    }
}
