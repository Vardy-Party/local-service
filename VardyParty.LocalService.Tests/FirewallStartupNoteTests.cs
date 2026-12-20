using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Discovery;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// The startup log must not claim firewall rules will be created when management is off (issue 32).
/// </summary>
public sealed class FirewallStartupNoteTests
{
    private static IConfiguration Build(string? discovery, string? manage, string? legacyManage = null)
    {
        var values = new Dictionary<string, string?>
        {
            [DiscoverySwitch.EnabledKey] = discovery,
            [FirewallManagementSwitch.ManageKey] = manage,
            [FirewallManagementSwitch.LegacyManageKey] = legacyManage,
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    // Unit: the setting itself.
    [Theory]
    [InlineData(null, null, true)]
    [InlineData("true", null, true)]
    [InlineData("false", null, false)]
    [InlineData(null, "false", false)]
    [InlineData("true", "false", true)] // the new key wins over the legacy one
    [InlineData("false", "true", false)]
    public void IsManaged_ReadsTheKeyThenTheLegacyKeyThenDefaultsToTrue(string? manage, string? legacy, bool expected)
    {
        // Arrange
        var configuration = Build(null, manage, legacy);

        // Act
        var managed = FirewallManagementSwitch.IsManaged(configuration);

        // Assert
        Assert.Equal(expected, managed);
    }

    // Business rule: what the operator is told, for every combination.
    [Theory]
    [InlineData(null, null, FirewallStartupNote.RulesWillBeCreated)]
    [InlineData("true", "true", FirewallStartupNote.RulesWillBeCreated)]
    [InlineData("true", "false", FirewallStartupNote.ManagementOff)]
    [InlineData("false", "true", FirewallStartupNote.DiscoveryOff)]
    [InlineData("false", "false", FirewallStartupNote.DiscoveryOff)]
    public void StartupNote_ClaimsRulesWillBeCreatedOnlyWhenBothSwitchesAllowIt(string? discovery, string? manage, FirewallStartupNote expected)
    {
        // Arrange
        var configuration = Build(discovery, manage);

        // Act
        var note = FirewallManagementSwitch.StartupNote(configuration);

        // Assert
        Assert.Equal(expected, note);
    }

    // E2E: the real service started with management off creates nothing and says so.
    [Fact]
    public async Task StartAsync_WithManagementOff_LogsItIsDisabledAndNeverSaysRulesWillBeCreated()
    {
        // Arrange
        var logger = new CapturingLogger<FirewallRuleService>();
        var service = new FirewallRuleService(Build(null, "false"), new DiscoveryRuntimeState { HttpPort = 5019, Capabilities = [] }, logger);

        // Act
        await service.StartAsync(CancellationToken.None);

        // Assert
        Assert.Contains(logger.Messages, m => m.Contains("disabled by configuration"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("will be created"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("Removed preexisting"));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
