using System.Net;
using System.Net.Sockets;
using System.Text;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// Trackers and ads never cross the VPN exit (Jon, 6 Dec 2026: "why google???" — page trackers
/// were most of the relay traffic on the TV). Stream hosts, CDNs and script CDNs still pass.
/// </summary>
public sealed class PopProxyBlocklistTests
{
    [Theory]
    [InlineData("www.google-analytics.com")]
    // Seen failing through the TV exit, 6 Dec 2026 20:28-20:37 (ad/pop-under networks).
    [InlineData("czernik.org")]
    [InlineData("onepyrincehyarey.org")]
    [InlineData("s10.histats.com")]
    [InlineData("trismic.fibulaeanicut.com")]
    [InlineData("pl29569919.profitableratecpmnetwork.com")]
    [InlineData("aqml.org")]
    [InlineData("google-analytics.com")]
    [InlineData("region1.analytics.google.com")]
    [InlineData("www.googletagmanager.com")]
    [InlineData("securepubads.g.doubleclick.net")]
    [InlineData("pagead2.googlesyndication.com")]
    [InlineData("s10.histats.com")]
    [InlineData("rapidadexchange.com")]
    [InlineData("usrpubtrck.com")]
    [InlineData("ACSCDN.COM.")]
    public void IsBlocked_AnalyticsAdsAndTrackers(string host)
    {
        Assert.True(PopProxyBlocklist.IsBlocked(host));
    }

    [Theory]
    [InlineData("www.google.com")]
    // A stream site's data API, statics, mirror and player must never be blocked.
    [InlineData("api.player.example.test")]
    [InlineData("statics.player.example.test")]
    [InlineData("mirror.player.example.test")]
    [InlineData("embed.player.example.test")]
    [InlineData("www.gstatic.com")]
    [InlineData("fonts.googleapis.com")]
    [InlineData("cdn.jsdelivr.net")]
    [InlineData("pages.streams.example.test")]
    [InlineData("hls.streams.example.test")]
    [InlineData("www.match-pages.example.test")]
    [InlineData("notdoubleclick.net")]
    [InlineData("198.51.100.10")]
    [InlineData("")]
    [InlineData(null)]
    public void IsBlocked_NotForStreamPagesCdnsOrLookalikes(string? host)
    {
        Assert.False(PopProxyBlocklist.IsBlocked(host));
    }

    [Fact]
    [Trait("Protocol", "SRV-RLY-01")]
    public async Task Proxy_AnswersForbiddenForATracker_WithoutDialling_AndCountsItRefused()
    {
        // Arrange
        var opened = new List<string>();
        var stats = new PopProxyStats();
        await using var proxy = new PopConnectProxy(
            (host, port, ct) =>
            {
                lock (opened)
                {
                    opened.Add(host);
                }

                return Task.FromException<Stream>(new IOException("must not dial"));
            },
            stats: stats);

        // Act
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, proxy.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("CONNECT www.google-analytics.com:443 HTTP/1.1\r\nHost: www.google-analytics.com:443\r\n\r\n"));
        var buffer = new byte[128];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var read = await stream.ReadAsync(buffer, timeout.Token);

        // Assert
        Assert.StartsWith("HTTP/1.1 403", Encoding.ASCII.GetString(buffer, 0, read), StringComparison.Ordinal);
        Assert.Empty(opened);
        Assert.Equal(1, stats.Snapshot()["www.google-analytics.com"].Rejected);
    }
}
