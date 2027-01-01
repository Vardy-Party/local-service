using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// A source build with <c>-p:WithPlugins=true</c> puts the plugin assemblies named in <c>packaging/plugins.json</c> next to the host
/// (local-service #108). Only the plugin target runs here, against a made-up plugins checkout and into a temporary folder.
/// </summary>
public sealed class SourceBuildPluginsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("ls-source-plugins-").FullName;

    [Fact]
    public async Task SourceBuild_WithPlugins_PutsEveryManifestPluginNextToTheHost()
    {
        // Arrange
        var ids = ManifestIds();
        var checkout = FakePluginsCheckout(ids);
        var output = Path.Combine(_root, "host-output") + Path.DirectorySeparatorChar;

        // Act
        var (exitCode, log) = await BuildPluginsAsync(checkout, output);

        // Assert
        Assert.True(exitCode == 0, log);
        Assert.Equal(
            ids.Select(id => id + ".dll").Order(StringComparer.Ordinal),
            Directory.GetFiles(output, "*.dll").Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal));
        // The TargetFrameworkAttribute's text: the build a release ships, not the netstandard2.1 one.
        Assert.All(
            Directory.GetFiles(output, "*.dll"),
            dll => Assert.Contains(".NETCoreApp,Version=v11.0", Encoding.UTF8.GetString(File.ReadAllBytes(dll))));
    }

    [Fact]
    public async Task SourceBuild_WithPluginsButAnIncompleteCheckout_FailsAndNamesTheMissingPlugin()
    {
        // Arrange
        var ids = ManifestIds();
        var checkout = FakePluginsCheckout(ids[..^1]);
        var output = Path.Combine(_root, "host-output") + Path.DirectorySeparatorChar;

        // Act
        var (exitCode, log) = await BuildPluginsAsync(checkout, output);

        // Assert
        Assert.NotEqual(0, exitCode);
        Assert.Contains("Plugins checkout", log);
        Assert.Contains(ids[^1] + ".csproj", log);
    }

    [Fact]
    public void StreamProbeDefaults_AreTheVersionsInThePluginManifest()
    {
        // Arrange
        var versions = Manifest().ToDictionary(p => p.Id, p => p.Version);
        var probe = File.ReadAllText(Path.Combine(RepoRoot(), "VardyParty.LocalService.StreamProbe", "VardyParty.LocalService.StreamProbe.csproj"));

        // Act
        var v1 = Regex.Match(probe, "<V1ScrapeVersion [^>]*>([^<]+)<").Groups[1].Value;
        var v2 = Regex.Match(probe, "<V2ScrapeVersion [^>]*>([^<]+)<").Groups[1].Value;

        // Assert
        Assert.Equal(versions["VardyParty.LocalService.V1.Scrape"], v1);
        Assert.Equal(versions["VardyParty.LocalService.V2.Scrape"], v2);
    }

    private static (string Id, string Version)[] Manifest()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "packaging", "plugins.json")));
        return json.RootElement.EnumerateArray()
            .Select(p => (p.GetProperty("id").GetString()!, p.GetProperty("version").GetString()!))
            .ToArray();
    }

    private static string[] ManifestIds() => Manifest().Select(p => p.Id).ToArray();

    private string FakePluginsCheckout(string[] ids)
    {
        var checkout = Path.Combine(_root, "plugins checkout");
        Directory.CreateDirectory(checkout);
        // Keep the made-up projects independent of anything above the temporary folder.
        File.WriteAllText(Path.Combine(checkout, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(checkout, "Directory.Build.targets"), "<Project />");
        foreach (var id in ids)
        {
            var folder = Directory.CreateDirectory(Path.Combine(checkout, id)).FullName;
            // As in the real checkout, the plugins that are not scrapers also target netstandard2.1. That build is made to fail
            // here, so building it at all is seen every time and not only when it happens to finish last.
            var frameworks = id.EndsWith(".Scrape", StringComparison.Ordinal)
                ? "<TargetFramework>net11.0</TargetFramework>"
                : "<TargetFrameworks>net11.0;netstandard2.1</TargetFrameworks>";
            File.WriteAllText(
                Path.Combine(folder, id + ".csproj"),
                $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{frameworks}</PropertyGroup></Project>");
            File.WriteAllText(
                Path.Combine(folder, "Marker.cs"),
                "#if !NET11_0\n#error only the net11.0 build belongs next to the host\n#endif\npublic sealed class Marker { }\n");
        }

        return checkout;
    }

    private async Task<(int ExitCode, string Log)> BuildPluginsAsync(string checkout, string output)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = RepoRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
                 {
                     "msbuild", Path.Combine("VardyParty.LocalService", "VardyParty.LocalService.csproj"),
                     "-t:BuildLocalPlugins", "-p:WithPlugins=true", "-p:PluginsRepo=" + checkout, "-p:OutDir=" + output,
                     "-p:LocalPluginsObjDir=" + Path.Combine(_root, "plugins-obj"), "-nodeReuse:false", "-nologo",
                 })
        {
            start.ArgumentList.Add(argument);
        }

        // No build server may outlive the test and keep the redirected pipes open.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["UseSharedCompilation"] = "false";

        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await standardOutput + await standardError);
    }

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "VardyParty.LocalService.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file still held by an ending build: the temporary folder is left behind.
        }
    }
}
