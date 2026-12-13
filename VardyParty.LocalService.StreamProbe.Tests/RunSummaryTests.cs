namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class RunSummaryTests
{
    private static readonly PluginVersion[] Packs =
    [
        new("V1.Scrape", "0.1.24+c74acae003fc6e21af87db4a32b29f28d19428f7"),
        new("Abstractions", "0.2.10"),
    ];

    private static RunSummary V1(
        int? frames = 3, int? done = 0, int? total = 7, int? failed = 0,
        IReadOnlyList<HostFailures>? hosts = null, long? load = 1200, bool found = false, string? how = null,
        IReadOnlyList<PluginVersion>? plugins = null) =>
        new("v1", "pages.example.test", frames, done, total, failed, hosts ?? [], load, 4500, found, how, plugins ?? Packs);

    [Fact]
    public void Format_NoneClicked_ShowsZeroOfTotal()
    {
        // Arrange
        var summary = V1(done: 0, total: 7);

        // Act
        var line = summary.Format();

        // Assert
        Assert.Contains(" clicked=0/7 ", line);
        Assert.StartsWith("SUMMARY mode=v1 host=pages.example.test frames=3 ", line);
    }

    [Fact]
    public void Format_SomeClicked_ShowsClickedOfTotal()
    {
        // Arrange
        var summary = V1(done: 2, total: 5);

        // Act
        var line = summary.Format();

        // Assert
        Assert.Contains(" clicked=2/5 ", line);
    }

    [Fact]
    public void Format_NoFrames_ShowsZeroFramesAndNotApplicableWhenNotReported()
    {
        // Arrange
        var noFrames = V1(frames: 0, done: 0, total: 0, load: null);
        var v2 = new RunSummary("v2", "match.example.test", null, null, null, null, [], null, 6073, false, null, []);

        // Act
        var zero = noFrames.Format();
        var notReported = v2.Format();

        // Assert
        Assert.Contains(" frames=0 clicked=0/0 ", zero);
        Assert.Contains(" pageload=n/a ", zero);
        Assert.Contains(" frames=n/a clicked=n/a filter-failed=n/a failed-hosts=none pageload=n/a elapsed=6073ms playlist=none plugins=none", notReported);
    }

    [Fact]
    public void Format_FilterWithFailedHosts_ListsWorstHostsFirstAndFoldsTheRest()
    {
        // Arrange
        var hosts = new[]
        {
            new HostFailures("quiet.example.test", 1, 0),
            new HostFailures("ads.example.test", 4, 2),
            new HostFailures("cdn.example.test", 3, 0),
            new HostFailures("a.example.test", 1, 0),
            new HostFailures("b.example.test", 1, 0),
            new HostFailures("c.example.test", 1, 0),
            new HostFailures("d.example.test", 1, 0),
        };
        var summary = V1(failed: 12, hosts: hosts);

        // Act
        var line = summary.Format();

        // Assert
        Assert.Contains(" filter-failed=12 ", line);
        Assert.Contains(" failed-hosts=ads.example.test(4+2pending),cdn.example.test(3),a.example.test(1),b.example.test(1),c.example.test(1),+2 ", line);
    }

    [Fact]
    public void Format_PluginVersions_AreSortedAndBuildMetadataIsShortened()
    {
        // Arrange
        var summary = V1();

        // Act
        var line = summary.Format();

        // Assert
        Assert.EndsWith(" plugins=Abstractions@0.2.10,V1.Scrape@0.1.24+c74acae", line);
    }

    [Fact]
    public void Format_PlaylistFound_NamesHowItWasFound()
    {
        // Arrange
        var found = V1(found: true, how: "network-content-type");
        var missing = V1(found: false, how: "ignored");

        // Act
        var foundLine = found.Format();
        var missingLine = missing.Format();

        // Assert
        Assert.Contains(" playlist=found(network-content-type) ", foundLine);
        Assert.Contains(" playlist=none ", missingLine);
    }

    [Fact]
    public void Format_UrlsAndQueryStrings_NeverReachTheLine()
    {
        // Arrange
        var hosts = new[]
        {
            new HostFailures("https://cdn.example.test:8443/seg/1.ts?token=SECRET1&sig=SECRET2", 2, 0),
            new HostFailures("tracker.example.test/pixel?id=SECRET3", 1, 0),
        };
        var summary = new RunSummary(
            "v1", "https://pages.example.test/live/page.html?auth=SECRET4#frag", 1, 0, 1, 3, hosts, 900, 2000, true,
            "network?key=SECRET5 x", Packs);

        // Act
        var line = summary.Format();

        // Assert
        Assert.DoesNotContain("SECRET", line);
        Assert.DoesNotContain("?", line);
        Assert.DoesNotContain("/live", line);
        Assert.Contains(" host=pages.example.test ", line);
        Assert.Contains("cdn.example.test(2)", line);
        Assert.Contains("tracker.example.test(1)", line);
    }

    [Fact]
    public void HostOnly_BlankOrOddInput_NeverThrows()
    {
        // Arrange
        string?[] inputs = [null, "", "   ", "/just/a/path"];

        // Act
        var results = inputs.Select(RunSummary.HostOnly).ToList();

        // Assert
        Assert.All(results, r => Assert.StartsWith("(unknown)", r));
    }
}
