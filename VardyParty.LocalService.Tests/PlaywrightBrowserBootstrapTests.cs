using Microsoft.Extensions.Configuration;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class PlaywrightBrowserBootstrapTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vardy-playwright-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void IsInstallOnStartupEnabled_DefaultsToTrueWhenUnset()
    {
        // Arrange
        var configuration = BuildConfiguration(null);

        // Act
        var enabled = PlaywrightBrowserBootstrap.IsInstallOnStartupEnabled(configuration);

        // Assert
        Assert.True(enabled);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    public void IsInstallOnStartupEnabled_HonoursConfiguredValue(string value, bool expected)
    {
        // Arrange
        var configuration = BuildConfiguration(value);

        // Act
        var enabled = PlaywrightBrowserBootstrap.IsInstallOnStartupEnabled(configuration);

        // Assert
        Assert.Equal(expected, enabled);
    }

    [Fact]
    public void IsBrowserMissing_TrueWhenDirectoryDoesNotExist()
    {
        // Act / Assert
        Assert.True(PlaywrightBrowserBootstrap.IsBrowserMissing(_directory));
    }

    [Fact]
    public void IsBrowserMissing_TrueWhenDirectoryIsEmpty()
    {
        // Arrange
        Directory.CreateDirectory(_directory);

        // Act / Assert
        Assert.True(PlaywrightBrowserBootstrap.IsBrowserMissing(_directory));
    }

    [Fact]
    public void IsBrowserMissing_FalseWhenABrowserDirectoryIsPresent()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_directory, "chromium-1234"));

        // Act / Assert
        Assert.False(PlaywrightBrowserBootstrap.IsBrowserMissing(_directory));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static IConfiguration BuildConfiguration(string? installOnStartup)
    {
        var values = new Dictionary<string, string?>();
        if (installOnStartup is not null)
        {
            values[PlaywrightBrowserBootstrap.InstallOnStartupKey] = installOnStartup;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
