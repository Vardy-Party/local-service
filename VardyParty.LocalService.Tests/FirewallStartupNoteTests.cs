using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
    [InlineData("yes", null, true)] // malformed: ignored, never throws
    [InlineData("yes", "false", false)] // malformed new key falls back to the legacy key
    [InlineData("", null, true)]
    public void IsManaged_ReadsTheKeyThenTheLegacyKeyThenDefaultsToTrue(string? manage, string? legacy, bool expected)
    {
        // Arrange
        var configuration = Build(null, manage, legacy);

        // Act
        var managed = FirewallManagementSwitch.IsManaged(configuration);

        // Assert
        Assert.Equal(expected, managed);
    }

    [Fact]
    public void InvalidValue_NamesTheKeyAndTextOfAMalformedSetting()
    {
        // Arrange
        var configuration = Build(null, "yes");

        // Act
        var invalid = FirewallManagementSwitch.InvalidValue(configuration);

        // Assert
        Assert.Equal((FirewallManagementSwitch.ManageKey, "yes"), invalid);
        Assert.Null(FirewallManagementSwitch.InvalidValue(Build(null, "false")));
    }

    // Business rule: which note applies, for every combination.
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

    // Business rule: the exact text per note and platform.
    [Fact]
    public void StartupLines_WhenManagementIsOn_NamesTheWindowsProfilesOnWindowsOnly()
    {
        // Arrange
        var note = FirewallStartupNote.RulesWillBeCreated;

        // Act
        var windows = FirewallManagementSwitch.StartupLines(note, windows: true, httpPort: 5019);
        var other = FirewallManagementSwitch.StartupLines(note, windows: false, httpPort: 5019);

        // Assert
        Assert.Equal(LogLevel.Information, windows[0].Level);
        Assert.Contains("'Private' and 'Public' network profiles", windows[0].Text);
        Assert.Contains("Windows Defender", windows[1].Text);
        Assert.Contains("will be created", other[0].Text);
        Assert.Contains("ufw", other[0].Text);
        Assert.Contains("5019-5573", other[0].Text);
        Assert.DoesNotContain(other, l => l.Text.Contains("Windows") || l.Text.Contains("Private"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupLines_WhenManagementIsOff_SaysSoNamesTheKeyAndPortsAndNeverSaysWillBeCreated(bool windows)
    {
        // Arrange
        var note = FirewallStartupNote.ManagementOff;

        // Act
        var lines = FirewallManagementSwitch.StartupLines(note, windows, httpPort: 5019);

        // Assert
        var line = Assert.Single(lines);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("Discovery:ManageFirewallRules=false", line.Text);
        Assert.Contains("creates no firewall rules", line.Text);
        Assert.Contains("operator's job", line.Text);
        Assert.Contains("5019-5573", line.Text);
        Assert.Contains("40129-40189", line.Text);
        Assert.DoesNotContain("will be created", line.Text);
    }

    [Fact]
    public void StartupLines_WhenDiscoveryIsOff_WarnsWithTheAddressAndNeverSaysWillBeCreated()
    {
        // Arrange
        var note = FirewallStartupNote.DiscoveryOff;

        // Act
        var lines = FirewallManagementSwitch.StartupLines(note, windows: true, httpPort: 5137);

        // Assert
        var line = Assert.Single(lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("Discovery:Enabled=false", line.Text);
        Assert.Contains("5137", line.Text);
        Assert.DoesNotContain("will be created", line.Text);
    }

    [Fact]
    public void LogStartup_WithAMalformedValue_WarnsAndKeepsManagementOn()
    {
        // Arrange
        var logger = new CapturingLogger<FirewallStartupNoteTests>();
        var configuration = Build(null, "yes");

        // Act
        FirewallManagementSwitch.LogStartup(logger, configuration, 5019, windows: false);

        // Assert
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("'yes' is not true or false"));
        Assert.Contains(logger.Messages, m => m.Contains("will be created"));
    }

    // Service tier: the real service started with management off creates nothing and says so.
    [Fact]
    public async Task StartAsync_WithManagementOff_LogsItIsDisabledAndRemovesNothing()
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

    // E2E: the whole host starts and Program.cs logs the line the operator reads.
    private sealed class HostFactory(string? discovery, string? manage, CapturingLoggerProvider logs) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "true");
            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            if (discovery is not null)
            {
                builder.UseSetting(DiscoverySwitch.EnabledKey, discovery);
            }

            if (manage is not null)
            {
                builder.UseSetting(FirewallManagementSwitch.ManageKey, manage);
            }

            builder.ConfigureLogging(l => l.AddProvider(logs));
        }
    }

    [Theory]
    [InlineData("true", "false", "creates no firewall rules", true)]
    [InlineData("true", "true", "will be created", false)]
    [InlineData("false", "true", "no firewall rule changes", false)]
    public async Task Startup_LogsTheFirewallLineThatIsTrueForTheSettings(string discovery, string manage, string expected, bool noWillBeCreated)
    {
        // Arrange
        var logs = new CapturingLoggerProvider();
        await using var factory = new HostFactory(discovery, manage, logs);

        // Act
        using var client = factory.CreateClient();
        // Wait for the asserted line itself: the host logs it after "Discovery configured", on its own thread, and
        // CreateClient can return between the two (issue 64).
        await WaitForLineAsync(logs, expected);
        var messages = logs.Entries.Select(e => e.Message).ToList();

        // Assert
        Assert.Contains(messages, m => m.Contains(expected));
        if (noWillBeCreated)
        {
            Assert.DoesNotContain(messages, m => m.Contains("will be created"));
        }
    }

    private static async Task WaitForLineAsync(CapturingLoggerProvider logs, string text)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!logs.Entries.Any(e => e.Message.Contains(text)) && DateTime.UtcNow < until)
        {
            await Task.Delay(50);
        }

        Assert.True(logs.Entries.Any(e => e.Message.Contains(text)), $"no line containing '{text}' within 15 s; logged: {string.Join(" | ", logs.Entries.Select(e => e.Message))}");
    }
}
