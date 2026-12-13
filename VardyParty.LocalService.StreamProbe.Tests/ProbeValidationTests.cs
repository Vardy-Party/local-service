namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class ProbeValidationTests
{
    [Theory]
    [InlineData("not a url")]
    [InlineData("/relative/page.html")]
    [InlineData("ftp://files.example/a.html")]
    [InlineData("file:///c:/a.html")]
    [InlineData("example.com/page")]
    public void Parse_PageThatIsNotAnAbsoluteHttpUrl_IsAnError(string page)
    {
        // Arrange
        string[] args = ["--v1", "https://ok.example/a.html", page];

        // Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.NotNull(o.Error);
        Assert.Contains("http", o.Error);
    }

    [Theory]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://127.0.0.1:0")]
    [InlineData("http://127.0.0.1:70000")]
    [InlineData("http://[::1]")]
    [InlineData("http://user:S3CR3T@127.0.0.1:8080")]
    [InlineData("http://127.0.0.1:8080/path")]
    [InlineData("https://127.0.0.1:8080")]
    [InlineData("socks5://127.0.0.1:1080")]
    [InlineData("127.0.0.1:8080")]
    [InlineData("http://:8080")]
    public void Parse_ProxyThatIsNotHttpHostAndExplicitPort_IsAnErrorThatNeverEchoesTheValue(string proxy)
    {
        // Arrange
        string[] args = ["--v1", "https://ok.example/a.html", "--proxy", proxy];

        // Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.NotNull(o.Error);
        Assert.Contains("--proxy", o.Error);
        Assert.DoesNotContain("S3CR3T", o.Error);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080", "127.0.0.1", 8080, "http://127.0.0.1:8080")]
    [InlineData("http://localhost:3128/", "localhost", 3128, "http://localhost:3128")]
    [InlineData("http://[::1]:8080", "::1", 8080, "http://[::1]:8080")]
    [InlineData("http://127.0.0.1:80", "127.0.0.1", 80, "http://127.0.0.1:80")]
    public void ProxyAddress_ReadsHostAndExplicitPort(string text, string host, int port, string url)
    {
        // Arrange / Act
        var ok = ProxyAddress.TryParse(text, out var address, out var error);

        // Assert
        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(host, address!.Host);
        Assert.Equal(port, address.Port);
        Assert.Equal(url, address.Url);
    }

    [Fact]
    public void Parse_ValidProxy_IsKeptInItsCanonicalForm()
    {
        // Arrange
        string[] args = ["--v2", "https://ok.example/m.html", "--proxy", " http://127.0.0.1:8080/ "];

        // Act
        var o = ProbeOptions.Parse(args);

        // Assert
        Assert.Null(o.Error);
        Assert.Equal("http://127.0.0.1:8080", o.Proxy);
    }

    [Fact]
    public void ValidateFiles_NamesTheOptionWhoseFileIsMissing()
    {
        // Arrange
        var o = ProbeOptions.Parse(["--v1", "https://ok.example/a.html", "--vpn-conf", "wg.conf", "--wireproxy", "wp.exe", "--play", "ffmpeg.exe"]);
        Func<string, bool> exists = path => path == "ffmpeg.exe";

        // Act
        var error = o.ValidateFiles(exists);

        // Assert
        Assert.Equal("--vpn-conf: file not found", error);
    }

    [Fact]
    public void ValidateFiles_WhenEveryNamedFileExistsOrNoneIsNamed_IsNull()
    {
        // Arrange
        var withFiles = ProbeOptions.Parse(["--v1", "https://ok.example/a.html", "--vpn-conf", "wg.conf", "--wireproxy", "wp.exe", "--play", "ff.exe"]);
        var withoutFiles = ProbeOptions.Parse(["--v1", "https://ok.example/a.html"]);

        // Act
        var found = withFiles.ValidateFiles(_ => true);
        var none = withoutFiles.ValidateFiles(_ => false);

        // Assert
        Assert.Null(found);
        Assert.Null(none);
    }

    [Theory]
    [InlineData("https://news.example/live/a.html", "news.example")]
    [InlineData("garbage", "(unparseable-page)")]
    [InlineData("", "(unparseable-page)")]
    public void HostOf_NeverThrows(string page, string expected)
    {
        // Arrange / Act
        var host = ProbeResult.HostOf(page);

        // Assert
        Assert.Equal(expected, host);
    }
}
