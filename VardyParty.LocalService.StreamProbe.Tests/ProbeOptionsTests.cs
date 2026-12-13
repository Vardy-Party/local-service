namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class ProbeOptionsTests
{
    [Fact]
    public void Parse_V1WithEverything_ReadsAllValues()
    {
        // Arrange
        string[] args =
        [
            "--v1", "https://one.example/a.html", "https://two.example/b.html", "--stream", "Main",
            "--vpn-conf", "profile.conf", "--wireproxy", "wp.exe", "--play", "ff.exe", "--play-seconds", "15",
        ];

        // Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.Null(o.Error);
        Assert.Equal(ProbeMode.V1, o.Mode);
        Assert.Equal(["https://one.example/a.html", "https://two.example/b.html"], o.Pages);
        Assert.Equal("Main", o.Stream);
        Assert.Equal("profile.conf", o.VpnConf);
        Assert.Equal("wp.exe", o.Wireproxy);
        Assert.Equal("ff.exe", o.Ffmpeg);
        Assert.Equal(15, o.PlaySeconds);
    }

    [Fact]
    public void Parse_V2WithProxy_UsesDefaultPlaySeconds()
    {
        // Arrange
        string[] args = ["https://match.example/m.html", "--v2", "--proxy", "http://127.0.0.1:8080"];

        // Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.Null(o.Error);
        Assert.Equal(ProbeMode.V2, o.Mode);
        Assert.Equal("http://127.0.0.1:8080", o.Proxy);
        Assert.Equal(ProbeOptions.DefaultPlaySeconds, o.PlaySeconds);
    }

    [Theory]
    [InlineData("https://one.example/a.html")]
    [InlineData("https://one.example/a.html", "--proxy", "http://127.0.0.1:1")]
    public void Parse_WithoutModeFlag_IsAnError(params string[] args)
    {
        // Arrange / Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.NotNull(o.Error);
        Assert.Contains("--v1", o.Error);
    }

    [Fact]
    public void Parse_BothModes_IsAnError()
    {
        // Arrange / Act
        var o = ProbeOptions.Parse(["--v1", "--v2", "https://one.example/a.html"]);

        // Assert
        Assert.Contains("mutually exclusive", o.Error);
    }

    [Theory]
    [InlineData("--v1")]
    [InlineData("--v1", "https://one.example/a.html", "--play")]
    [InlineData("--v1", "https://one.example/a.html", "--play-seconds", "zero")]
    [InlineData("--v1", "https://one.example/a.html", "--play-seconds", "0")]
    [InlineData("--v1", "https://one.example/a.html", "--bogus")]
    [InlineData("--v1", "https://one.example/a.html", "--wireproxy", "wp.exe")]
    [InlineData("--v1", "https://one.example/a.html", "--vpn-conf", "p.conf", "--wireproxy", "wp.exe", "--proxy", "http://127.0.0.1:1")]
    [InlineData("--v1", "https://one.example/a.html", "--vpn-conf", "p.conf")]
    public void Parse_BadArguments_AreAnError(params string[] args)
    {
        // Arrange / Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.NotNull(o.Error);
    }
}
