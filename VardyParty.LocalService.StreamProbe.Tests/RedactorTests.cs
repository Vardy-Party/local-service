namespace VardyParty.LocalService.StreamProbe.Tests;

public sealed class RedactorTests
{
    // Fictional 32-byte key in WireGuard's base64 shape (43 chars and '=').
    private const string FakeKey = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    [Theory]
    [InlineData("https://cdn.example/token-s3cr3t/live/index.m3u8", "s3cr3t")]
    [InlineData("https://cdn.example/live/index.m3u8?token=s3cr3t&x=1", "s3cr3t")]
    [InlineData("https://cdn.example/live/index.m3u8?a=1&sig=s3cr3t", "s3cr3t")]
    [InlineData("https://cdn.example/live/index.m3u8?hdnts=exp=1~hmac=s3cr3t", "s3cr3t")]
    public void Redact_RemovesTokensFromUrls(string text, string secret)
    {
        // Arrange / Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.DoesNotContain(secret, redacted);
        Assert.Contains("cdn.example", redacted);
    }

    [Theory]
    [InlineData("https://cdn.example/a.m3u8?foo=1&access_token=S3CR3T")]
    [InlineData("https://cdn.example/a.m3u8?api_key=S3CR3T&md5=S3CR3T&st=S3CR3T")]
    [InlineData("https://cdn.example/a.m3u8?X-Amz-Signature=S3CR3T")]
    [InlineData("https://cdn.example/a.m3u8?hmac=S3CR3T&exp=1")]
    [InlineData("https://cdn.example/a.m3u8?exp=1&e=S3CR3T;st=S3CR3T")]
    [InlineData("https://cdn.example/a.m3u8?a=1&b=2&c=S3CR3T#frag")]
    [InlineData("{\"u\":\"https://cdn.example/a.m3u8?a=1\\u0026token=S3CR3T\\u0026b=S3CR3T\"}")]
    [InlineData("{\"u\":\"https://cdn.example/a.m3u8?a=1\\u0026session=S3CR3T\"}")]
    public void Redact_MasksEveryQueryValueWhateverTheParameterIsCalled(string text)
    {
        // Arrange / Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.DoesNotContain("S3CR3T", redacted);
        Assert.Contains("cdn.example/a.m3u8?", redacted);
    }

    [Fact]
    public void Redact_KeepsQueryKeysSoALineStaysReadable()
    {
        // Arrange / Act
        var redacted = Redactor.Redact("https://cdn.example/a.m3u8?token=s3cr3t&quality=hd");

        // Assert
        Assert.Equal($"https://cdn.example/a.m3u8?token={Redactor.Mask}&quality={Redactor.Mask}", redacted);
    }

    [Theory]
    [InlineData("Cookie: session=S3CR3T; Authorization: Bearer S3CR3T")]
    [InlineData("authorization: Basic S3CR3T")]
    [InlineData("Proxy-Authorization: Basic S3CR3T")]
    [InlineData("Set-Cookie: id=S3CR3T; Path=/; HttpOnly")]
    [InlineData("X-Auth-Token: S3CR3T")]
    [InlineData("{\"Cookie\":\"a=S3CR3T\"}")]
    [InlineData("failed with header value Bearer S3CR3T for the request")]
    public void Redact_MasksCookiesAndAuthorizationText(string text)
    {
        // Arrange / Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.DoesNotContain("S3CR3T", redacted);
    }

    [Theory]
    [InlineData("http://user:S3CR3T@127.0.0.1:8080")]
    [InlineData("=== https://page.example/a.html (proxy: http://user:S3CR3T@127.0.0.1:8080)")]
    [InlineData("https://S3CR3T@cdn.example/a.m3u8")]
    public void Redact_MasksUrlUserInfo(string text)
    {
        // Arrange / Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.DoesNotContain("S3CR3T", redacted);
        Assert.Contains("@", redacted);
    }

    [Fact]
    public void Redact_RemovesWireGuardKeysAndProfileKeyLines()
    {
        // Arrange
        var text = $"PrivateKey = {FakeKey}\nPublicKey={FakeKey}\nstray {FakeKey} value";

        // Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.DoesNotContain(FakeKey, redacted);
        Assert.Contains("PrivateKey = " + Redactor.Mask, redacted);
    }

    [Fact]
    public void Redact_LeavesPlainTextAlone()
    {
        // Arrange
        const string text = "RESULT streams.example resolve=200 health=Healthy playback=not-run";

        // Act
        var redacted = Redactor.Redact(text);

        // Assert
        Assert.Equal(text, redacted);
        Assert.Equal("", Redactor.Redact(null));
    }

    [Fact]
    public void Url_KeepsSchemeHostAndPathOnly()
    {
        // Arrange / Act
        var url = Redactor.Url("https://cdn.example/token-abc/live/index.m3u8?token=xyz");

        // Assert
        Assert.DoesNotContain("abc", url);
        Assert.DoesNotContain("xyz", url);
        Assert.StartsWith("https://cdn.example/", url);
        Assert.Equal("(none)", Redactor.Url(null));
    }
}
