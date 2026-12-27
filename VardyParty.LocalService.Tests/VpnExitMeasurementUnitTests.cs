using System.Net;
using Microsoft.AspNetCore.Http;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

public sealed class VpnExitMeasurementUnitTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static VpnExitResult Result(VpnRelay relay, int readable) => new(relay, readable, 12);

    [Fact]
    public void Samples_KeepTheNewestLinkOfEachSite()
    {
        // Arrange
        var samples = new VpnExitSamples();
        samples.Record("https://one.example.test/old", null);
        samples.Record("https://two.example.test/page", "Chip");

        // Act
        samples.Record("https://one.example.test/new", null);
        samples.Record("not an address", null);

        // Assert
        Assert.Equal(
            [new VpnExitSample("https://one.example.test/new", null), new VpnExitSample("https://two.example.test/page", "Chip")],
            samples.Take());
    }

    [Fact]
    public void Samples_HoldAtMostTwelveSites_AndForgetOldOnes()
    {
        // Arrange
        var time = new Clock();
        var samples = new VpnExitSamples(time);
        for (var site = 0; site <= VpnExitSamples.MaxSites; site++)
        {
            samples.Record($"https://site{site}.example.test/", null);
        }

        // Act
        var fresh = samples.Take();
        time.Now += VpnExitSamples.MaxAge + TimeSpan.FromSeconds(1);
        var stale = samples.Take();

        // Assert
        Assert.Equal(VpnExitSamples.MaxSites, fresh.Count);
        Assert.DoesNotContain(fresh, sample => sample.Url.Contains("site0."));
        Assert.Empty(stale);
    }

    [Fact]
    public void TheRelayList_KeepsOnlyCompleteActiveServers()
    {
        // Arrange
        var json = """
            {"locations":{"aa-alder":{"city":"Alder","country":"Land AA","latitude":1.5,"longitude":2.5}},
             "wireguard":{"relays":[
              {"hostname":"good","location":"aa-alder","active":true,"ipv4_addr_in":"192.0.2.1","public_key":"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE="},
              {"hostname":"off","location":"aa-alder","active":false,"ipv4_addr_in":"192.0.2.2","public_key":"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE="},
              {"hostname":"no-place","location":"zz-gone","active":true,"ipv4_addr_in":"192.0.2.3","public_key":"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE="},
              {"hostname":"bad-key","location":"aa-alder","active":true,"ipv4_addr_in":"192.0.2.4","public_key":"nope"},
              {"hostname":"bad-address","location":"aa-alder","active":true,"ipv4_addr_in":"x\ny","public_key":"AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE="}
             ]}}
            """;

        // Act
        var relay = Assert.Single(VpnRelayList.Parse(json));

        // Assert
        Assert.Equal(("good", "Alder", "AA", "192.0.2.1:51820"), (relay.Hostname, relay.City, relay.CountryCode, relay.Endpoint));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void SomethingThatIsNotARelayList_HasNoServers(string json)
    {
        // Arrange

        // Act
        var relays = VpnRelayList.Parse(json);

        // Assert
        Assert.Empty(relays);
    }

    [Fact]
    public void TheShortList_IsNearTheViewer_OnePerCity_AndNotAllOneCountry()
    {
        // Arrange
        var current = FictionalRelays.Relay(1, "AA", "Alder", 0, 0);
        VpnRelay[] relays =
        [
            current,
            FictionalRelays.Relay(2, "AA", "Alder", 0, 0),
            FictionalRelays.Relay(3, "AA", "Birch", 1, 1),
            FictionalRelays.Relay(4, "AA", "Cedar", 2, 2),
            FictionalRelays.Relay(5, "BB", "Fir", 9, 9),
            FictionalRelays.Relay(6, "BB", "Fir", 9, 9),
            FictionalRelays.Relay(7, "CC", "Oak", 4, 4)
        ];

        // Act
        var picked = VpnRelayList.Nearest(relays, (0, 0), [current], count: 3);

        // Assert: the current city is skipped, one more of country AA is allowed, and Fir gives one server.
        Assert.Equal([relays[2], relays[6], relays[4]], picked);
    }

    [Theory]
    [InlineData("BB", 10, 10)]
    [InlineData("bb", 10, 10)]
    [InlineData("ZZ", 0, 0)]
    [InlineData(null, 0, 0)]
    public void TheViewersPlace_IsTheirCountry_ElseTheCurrentServer(string? country, double latitude, double longitude)
    {
        // Arrange
        var current = FictionalRelays.Relay(1, "AA", "Alder", 0, 0);
        VpnRelay[] relays = [current, FictionalRelays.Relay(2, "BB", "Fir", 9, 9), FictionalRelays.Relay(3, "BB", "Oak", 11, 11)];

        // Act
        var anchor = VpnRelayList.Anchor(relays, country, current);

        // Assert
        Assert.Equal((latitude, longitude), anchor);
    }

    [Theory]
    [InlineData(0, 0, false, VpnRecommendationReasons.NoneReadable)]
    [InlineData(7, 10, false, VpnRecommendationReasons.CurrentIsGoodEnough)]
    [InlineData(6, 10, true, VpnRecommendationReasons.Better)]
    [InlineData(0, 1, true, VpnRecommendationReasons.Better)]
    [InlineData(9, 3, false, VpnRecommendationReasons.CurrentIsGoodEnough)]
    public void TheCurrentServerIsLeft_OnlyWhenAnotherReadsClearlyMore(int currentReads, int otherReads, bool change, string reason)
    {
        // Arrange

        // Act
        var advice = VpnExitRecommendation.Choose(
            Result(FictionalRelays.Current, currentReads), [Result(FictionalRelays.Near, otherReads)]);

        // Assert
        Assert.Equal((change, reason), (advice.Change, advice.Reason));
        Assert.Equal(change ? FictionalRelays.Near : FictionalRelays.Current, advice.Relay);
    }

    [Fact]
    public void BetweenEqualServers_TheNearerIsRecommended()
    {
        // Arrange
        VpnExitResult[] others = [Result(FictionalRelays.Near, 8), Result(FictionalRelays.Far, 8)];

        // Act
        var advice = VpnExitRecommendation.Choose(Result(FictionalRelays.Current, 0), others);

        // Assert
        Assert.Equal(FictionalRelays.Near, advice.Relay);
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXT-X-TARGETDURATION:4\n", null, true)]
    [InlineData("\uFEFF#EXTM3U\n", null, true)]
    [InlineData("<html>blocked</html>", null, false)]
    [InlineData(null, null, false)]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow/index.m3u8\n", "#EXTM3U\n", true)]
    [InlineData("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\nlow/index.m3u8\n", null, false)]
    [Trait("Protocol", "SRV-MSR-06")]
    public async Task APlaylistIsReadable_OnlyWhenItAndItsFirstVariantAreOne(string? first, string? variant, bool readable)
    {
        // Arrange
        await using var internet = new FakeInternet(address => address.EndsWith("/low/index.m3u8") ? variant : first);

        // Act
        var result = await VpnPlaylistProbe.IsReadableAsync(
            "http://cdn.example.test/live/master.m3u8",
            new Dictionary<string, string> { ["referer"] = "http://page.example.test/", ["host"] = "elsewhere.example.test" },
            internet.ProxyUrl,
            CancellationToken.None);

        // Assert
        Assert.Equal(readable, result);
        Assert.Equal("http://cdn.example.test/live/master.m3u8", internet.Requested.First());
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("not an address")]
    public async Task AnAddressThatIsNotHttp_IsNotRead(string url)
    {
        // Arrange
        await using var internet = new FakeInternet(_ => "#EXTM3U\n");

        // Act
        var result = await VpnPlaylistProbe.IsReadableAsync(url, new Dictionary<string, string>(), internet.ProxyUrl, CancellationToken.None);

        // Assert
        Assert.False(result);
        Assert.Empty(internet.Requested);
    }

    [Theory]
    [InlineData("busy", "busy")]
    [InlineData("playing", "playing")]
    [InlineData("bad-peer", "bad-peer")]
    [InlineData("start-failed", "start-failed")]
    [InlineData("not-exit", "not-exit")]
    [InlineData("a line the exit made up", "unknown")]
    [InlineData(null, "unknown")]
    public void OnlyTheProtocolsFailureWords_AreKept(string? sent, string kept)
    {
        // Arrange

        // Act
        var reason = VpnMeasureLink.FailureReason(sent);

        // Assert
        Assert.Equal(kept, reason);
    }

    [Fact]
    public async Task ALostCarrier_FailsWhateverWaitsOnATunnel()
    {
        // Arrange
        var link = new VpnMeasureLink();

        // Act
        link.Lost();

        // Assert
        await Assert.ThrowsAsync<IOException>(() => link.Answer.Task);
        Assert.True(link.Closed.Task.IsCanceled);
        Assert.False(link.IsOpen);
    }

    [Theory]
    [InlineData("192.0.2.20", false, true)]
    [InlineData("192.0.2.20", true, false)]
    [InlineData("127.0.0.1", false, false)]
    public void AskingForAMeasurement_PresentsTheTunnelToken_SoItNeverCrossesTheNetworkInClear(string peer, bool https, bool refused)
    {
        // Arrange
        var context = new DefaultHttpContext();
        context.Request.Path = "/vpn/measure";
        context.Request.Scheme = https ? "https" : "http";
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);

        // Act
        var result = VpnSecretTransport.Refuses(context);

        // Assert
        Assert.Equal(refused, result);
    }
}
