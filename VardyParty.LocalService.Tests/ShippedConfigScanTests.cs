using System.Diagnostics;
using System.Text;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>Finds shipped files that name the developer VPN profile switch. Tracked files only, BOM aware, root-relative skips.</summary>
internal static class ShippedConfigScan
{
    // Build output and tooling folders are skipped at any depth.
    private static readonly string[] SkippedAtAnyDepth = ["bin", "obj", ".git", "node_modules"];

    // Folders that are not shipped config, skipped only when they sit at the repository root.
    private static readonly string[] SkippedAtRoot = ["docs", "artifacts", "local-nuget", "browsers"];

    /// <summary>Repository-relative paths from <c>git ls-files</c>; the file system is walked only when git cannot answer.</summary>
    public static IReadOnlyList<string> TrackedFiles(string root)
    {
        try
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.quotepath=off");
            start.ArgumentList.Add("ls-files");
            start.ArgumentList.Add("-z");
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode == 0 && output.Length > 0)
            {
                return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Replace('/', Path.DirectorySeparatorChar)).ToArray();
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            // git is not installed or this is not a checkout (an exported source archive): walk instead.
        }

        return Walk(root, root).ToArray();
    }

    /// <param name="relativePath">Relative to the repository root.</param>
    public static bool IsScanned(string relativePath)
    {
        var parts = relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var directories = parts[..^1];
        if (directories.Any(d => SkippedAtAnyDepth.Contains(d, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (directories.Length > 0 && SkippedAtRoot.Contains(directories[0], StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        return !relativePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MentionsDevProfile(string root, string relativePath)
    {
        var path = Path.Combine(root, relativePath);
        try
        {
            if (new FileInfo(path).Length > 20_000_000)
            {
                return false;
            }

            return MentionsDevProfile(Decode(File.ReadAllBytes(path)));
        }
        catch (IOException)
        {
            // A file another process holds open is not a checked-in config file.
            return false;
        }
    }

    // The key in any shipped spelling: Vpn:DevUserProfile, Vpn__DevUserProfile, a JSON/YAML/XML entry. A plain
    // identifier that merely contains the words (a parameter named devUserProfile) is not the key.
    private static readonly System.Text.RegularExpressions.Regex KeySpelling = new(
        @"Vpn\s*(?::|__|\.)\s*DevUserProfile|[""']DevUserProfile[""']\s*:|^\s*DevUserProfile\s*:|<DevUserProfile\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline,
        TimeSpan.FromSeconds(5));

    public static bool MentionsDevProfile(string text) =>
        KeySpelling.IsMatch(text) || text.Contains(VpnDevProfile.EnvironmentVariable, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Text of a file whatever its encoding: a byte order mark picks UTF-8, UTF-16 or UTF-32; without one the
    /// bytes are read as Latin1 and NULs are dropped, which also exposes BOM-less UTF-16 text.
    /// </summary>
    public static string Decode(byte[] bytes)
    {
        string text;
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE && bytes[2] == 0 && bytes[3] == 0)
        {
            text = Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
        }
        else if (bytes.Length >= 4 && bytes[0] == 0 && bytes[1] == 0 && bytes[2] == 0xFE && bytes[3] == 0xFF)
        {
            text = new UTF32Encoding(bigEndian: true, byteOrderMark: true).GetString(bytes, 4, bytes.Length - 4);
        }
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            text = Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            text = Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }
        else
        {
            text = Encoding.Latin1.GetString(bytes);
        }

        return text.Replace("\0", "", StringComparison.Ordinal);
    }

    private static IEnumerable<string> Walk(string root, string directory)
    {
        foreach (var file in Directory.EnumerateFiles(directory))
        {
            yield return Path.GetRelativePath(root, file);
        }

        foreach (var child in Directory.EnumerateDirectories(directory))
        {
            if (!SkippedAtAnyDepth.Contains(Path.GetFileName(child), StringComparer.OrdinalIgnoreCase))
            {
                foreach (var file in Walk(root, child))
                {
                    yield return file;
                }
            }
        }
    }
}

public sealed class ShippedConfigScanTests : IDisposable
{
    private const string Key = "Vpn__DevUserProfile";

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "scan-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_repo))
        {
            foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repo, recursive: true);
        }
    }

    [Theory]
    [InlineData("VardyParty.LocalService/appsettings.json", true)]
    [InlineData("packaging/windows/docs/appsettings.json", true)]
    [InlineData("snap/artifacts/appsettings.json", true)]
    [InlineData("packaging/browsers/appsettings.json", true)]
    [InlineData("docs/appsettings.json", false)]
    [InlineData("artifacts/appsettings.json", false)]
    [InlineData("local-nuget/appsettings.json", false)]
    [InlineData("browsers/chromium/appsettings.json", false)]
    [InlineData("VardyParty.LocalService/bin/Debug/appsettings.json", false)]
    [InlineData("a/b/obj/appsettings.json", false)]
    [InlineData("tools/node_modules/x/appsettings.json", false)]
    [InlineData("README.md", false)]
    public void IsScanned_SkipsDocsAndArtifactsOnlyAtTheRootAndBuildFoldersAtAnyDepth(string relative, bool scanned)
    {
        // Arrange
        var native = relative.Replace('/', Path.DirectorySeparatorChar);

        // Act
        var result = ShippedConfigScan.IsScanned(native);

        // Assert
        Assert.Equal(scanned, result);
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public void Decode_FindsTheKeyWhateverTheEncoding(string name, byte[] bytes)
    {
        // Arrange / Act
        var text = ShippedConfigScan.Decode(bytes);

        // Assert
        Assert.True(ShippedConfigScan.MentionsDevProfile(text), name);
    }

    public static TheoryData<string, byte[]> Encodings()
    {
        var content = $"{{\"{Key}\": \"true\"}}";
        return new TheoryData<string, byte[]>
        {
            { "utf8", Encoding.UTF8.GetBytes(content) },
            { "utf8-bom", [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(content)] },
            { "utf16-le-bom", [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(content)] },
            { "utf16-be-bom", [.. Encoding.BigEndianUnicode.GetPreamble(), .. Encoding.BigEndianUnicode.GetBytes(content)] },
            { "utf16-le-no-bom", Encoding.Unicode.GetBytes(content) },
            { "utf32-le-bom", [.. Encoding.UTF32.GetPreamble(), .. Encoding.UTF32.GetBytes(content)] },
        };
    }

    [Theory]
    [InlineData("builder.Configuration[\"Vpn:DevUserProfile\"] = \"true\";", true)]
    [InlineData("Vpn__DevUserProfile=true", true)]
    [InlineData("{ \"Vpn\": { \"DevUserProfile\": true } }", true)]
    [InlineData("Vpn:\n  DevUserProfile: true", true)]
    [InlineData("<DevUserProfile>true</DevUserProfile>", true)]
    [InlineData("var gate = ForHost(testingHost: false, devUserProfile: vpnDevProfile.Active);", false)]
    [InlineData("builder.Configuration.GetValue(VpnDevProfile.ConfigKey, false)", false)]
    public void MentionsDevProfile_MatchesTheKeyButNotAnIdentifierThatContainsTheWords(string text, bool expected)
    {
        // Arrange / Act
        var result = ShippedConfigScan.MentionsDevProfile(text);

        // Assert
        Assert.Equal(expected, result);
    }

    [Fact]
    public void TrackedFiles_ListsCommittedFilesAndNotAnUntrackedOrIgnoredOverride()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_repo, "App"));
        Git("init", "-q");
        File.WriteAllText(Path.Combine(_repo, ".gitignore"), "appsettings.Local.json\n");
        File.WriteAllText(Path.Combine(_repo, "App", "appsettings.json"), "{}");
        File.WriteAllText(Path.Combine(_repo, "App", "appsettings.Local.json"), $"{{\"{Key}\": \"true\"}}");
        File.WriteAllText(Path.Combine(_repo, "App", "scratch.json"), $"{{\"{Key}\": \"true\"}}");
        Git("add", ".gitignore", Path.Combine("App", "appsettings.json"));

        // Act
        var tracked = ShippedConfigScan.TrackedFiles(_repo);

        // Assert
        Assert.Contains(Path.Combine("App", "appsettings.json"), tracked);
        Assert.DoesNotContain(Path.Combine("App", "appsettings.Local.json"), tracked);
        Assert.DoesNotContain(Path.Combine("App", "scratch.json"), tracked);
    }

    [Fact]
    public void MentionsDevProfile_ForATrackedUtf16File_IsFound()
    {
        // Arrange
        Directory.CreateDirectory(_repo);
        var relative = "appsettings.json";
        File.WriteAllBytes(Path.Combine(_repo, relative), [.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes($"{{\"{Key}\": \"true\"}}")]);

        // Act
        var mentioned = ShippedConfigScan.MentionsDevProfile(_repo, relative);

        // Assert
        Assert.True(mentioned);
    }

    private void Git(params string[] args)
    {
        Directory.CreateDirectory(_repo);
        var start = new ProcessStartInfo("git") { WorkingDirectory = _repo, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }
}
