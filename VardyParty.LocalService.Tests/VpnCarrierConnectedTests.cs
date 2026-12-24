using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>
/// <c>GET /vpn</c> says whether this service holds the asking connection's <c>/vpn/tunnel</c> socket (local-service #77):
/// a client restarts its carrier on <c>false</c>, so a socket left half-open by a service restart does not stay for ever.
/// </summary>
public sealed class VpnCarrierConnectedTests
{
    private const string Holder = "tv-blue-heron";

    // Unit

    [Fact]
    public void CarrierConnected_WithoutAConnectionId_HasNoAnswer()
    {
        // Arrange
        var hub = new VpnTunnelHub();

        // Act
        var connected = hub.CarrierConnected(null);

        // Assert
        Assert.Null(connected);
    }

    [Fact]
    public void CarrierConnected_ForAConnectionTheHubDoesNotHold_IsFalse()
    {
        // Arrange
        var hub = new VpnTunnelHub();

        // Act
        var connected = hub.CarrierConnected(Holder);

        // Assert
        Assert.False(connected);
    }

    // Business rules

    [Fact]
    public async Task WhenAClientsTunnelIsHeld_ItIsTold_AndAnotherClientIsToldItsOwnIsNot()
    {
        // Arrange
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(Holder, new RouteGuardTests.VerifiedProbe());
        await using var host = factory;
        using var tunnel = socket;

        // Act
        var holder = await CarrierConnectedAsync(client, Holder);
        var other = await CarrierConnectedAsync(client, "phone-grey-owl");

        // Assert
        Assert.Equal(JsonValueKind.True, holder);
        Assert.Equal(JsonValueKind.False, other);
    }

    [Fact]
    public async Task WhenTheCallerDoesNotNameItsConnection_ItGetsNoValue()
    {
        // Arrange
        var (factory, client, socket, _) = await RealHostVpnFixture.StartAsync(Holder, new RouteGuardTests.VerifiedProbe());
        await using var host = factory;
        using var tunnel = socket;

        // Act
        var unnamed = await CarrierConnectedAsync(client, connection: null);

        // Assert
        Assert.Equal(JsonValueKind.Null, unnamed);
    }

    // End to end

    [Fact]
    public async Task AfterTheServiceRestarts_AClientStillHoldingItsOldSocketIsToldItIsNotConnected()
    {
        // Arrange: the client's end of the socket is never closed, as on a TV that did not see the service go.
        var (before, _, socket, _) = await RealHostVpnFixture.StartAsync(Holder, new RouteGuardTests.VerifiedProbe());
        await using var stopped = before;
        using var tunnel = socket;
        await using var restarted = new LocalServiceWebApplicationFactory();

        // Act
        var connected = await CarrierConnectedAsync(restarted.CreateClient(), Holder);

        // Assert
        Assert.Equal(WebSocketState.Open, tunnel.State);
        Assert.Equal(JsonValueKind.False, connected);
    }

    private static async Task<JsonValueKind> CarrierConnectedAsync(HttpClient client, string? connection)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/vpn");
        if (connection is not null)
            request.Headers.TryAddWithoutValidation("X-Vardy-Connection", connection);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("carrierConnected").ValueKind;
    }
}
