using System.Net;
using Microsoft.AspNetCore.Http;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

/// <summary>Protocol SRV-SEC-02: VPN secrets never cross the LAN in plain text.</summary>
public sealed class VpnSecretTransportTests
{
    [Theory]
    [Trait("Protocol", "SRV-SEC-02")]
    [InlineData("/vpn/profile")]
    [InlineData("/vpn/enable")]
    [InlineData("/vpn/ready")]
    [InlineData("/vpn/stage")]
    [InlineData("/vpn/disable")]
    [InlineData("/vpn/tunnel")]
    [InlineData("/VPN/Enable/")]
    public void EveryRouteThatCarriesTheConfOrTheTunnelToken_IsRefusedOverPlainHttpFromTheLan(string path)
    {
        // Arrange — an old TV client on the deprecated HTTP listener.
        var context = Request("http", path, "192.168.1.108");

        // Act / Assert
        Assert.True(VpnSecretTransport.Refuses(context));
    }

    [Theory]
    [Trait("Protocol", "SRV-SEC-02")]
    [InlineData("/vpn")]
    [InlineData("/vpn/self-test")]
    [InlineData("/play/https%3A%2F%2Fexample.com")]
    [InlineData("/v2")]
    [InlineData("/health")]
    public void RoutesWithoutAVpnSecret_StillServeOldClientsOverHttp(string path)
    {
        Assert.False(VpnSecretTransport.Refuses(Request("http", path, "192.168.1.108")));
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-02")]
    public void SecretRoutes_AreServedOverHttpsFromTheLan()
    {
        Assert.False(VpnSecretTransport.Refuses(Request("https", "/vpn/enable", "192.168.1.108")));
    }

    [Theory]
    [Trait("Protocol", "SRV-SEC-02")]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void SecretRoutes_AreServedOverLoopbackHttp_BecauseNothingCrossesTheNetwork(string peer)
    {
        Assert.False(VpnSecretTransport.Refuses(Request("http", "/vpn/enable", peer)));
    }

    [Fact]
    [Trait("Protocol", "SRV-SEC-02")]
    public void AnIpv4MappedLanPeer_IsStillTheLan()
    {
        Assert.True(VpnSecretTransport.Refuses(Request("http", "/vpn/profile", "::ffff:192.168.1.108")));
    }

    private static DefaultHttpContext Request(string scheme, string path, string peer)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        return context;
    }
}
