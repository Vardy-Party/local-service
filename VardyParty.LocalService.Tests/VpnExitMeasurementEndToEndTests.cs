using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Active measurement through the real host, its tunnel socket, <c>/vpn/measure</c> and <c>GET /vpn</c> (local-service #94).</summary>
public sealed class VpnExitMeasurementEndToEndTests
{
    /// <summary>A <c>/play</c> plugin that resolves every page.</summary>
    private sealed class ResolvingPlugins : IPluginHost
    {
        public object? Find(IServiceProvider services, string operation) => new();

        public IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy) => new MemoryStream();

        public Task<object> ResolveAsync(
            IServiceProvider services, string operation, string targetUrl, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
            CancellationToken cancellationToken) =>
            Task.FromResult<object>(new { StatusCode = 200, Url = "https://cdn.example.test/live.m3u8", Error = (string?)null });

        public async IAsyncEnumerable<object> StreamAsync(
            IServiceProvider services, string operation, string pageUrl, string? stream, bool listOnly, bool streamResults,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private static string? Text(JsonElement element, string name) => element.GetProperty(name).GetString();

    private static (string? Server, int Readable)[] Servers(JsonElement measurement) =>
        measurement.GetProperty("servers").EnumerateArray()
            .Select(server => (server.GetProperty("server").GetString(), server.GetProperty("readable").GetInt32()))
            .ToArray();

    private static HttpRequestMessage Play(VpnMeasurementHarness harness, string page) =>
        RealHostVpnFixture.Request(HttpMethod.Get, "/play/" + Uri.EscapeDataString(page), harness.Connection);

    [Fact]
    public async Task LinksThatPlayed_AreMeasuredThroughEveryServer_AndTheBetterOneIsRecommended()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: 1, links: 0, plugins: new ResolvingPlugins());
        harness.Tunnels.Readable[FictionalRelays.Near.Hostname] = 2;
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 4;
        for (var link = 0; link < 4; link++)
        {
            using var play = Play(harness, $"https://site{link}.example.test/match");
            using var played = await harness.Client.SendAsync(play).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(HttpStatusCode.OK, played.StatusCode);
        }

        // Act
        var measurement = await harness.MeasureAsync();

        // Assert
        Assert.Equal(VpnMeasurementStates.Done, Text(measurement, "state"));
        Assert.Equal(4, measurement.GetProperty("samples").GetInt32());
        Assert.Equal(FictionalRelays.Current.Hostname, Text(measurement, "current"));
        Assert.Equal(
            [(FictionalRelays.Current.Hostname, 1), (FictionalRelays.Near.Hostname, 2), (FictionalRelays.Far.Hostname, 4)],
            Servers(measurement));
        var recommended = measurement.GetProperty("recommended");
        Assert.Equal(FictionalRelays.Far.Hostname, Text(recommended, "server"));
        Assert.Equal(FictionalRelays.Far.Endpoint, Text(recommended, "endpoint"));
        Assert.Equal(FictionalRelays.Far.PublicKey, Text(recommended, "publicKey"));
        Assert.True(recommended.GetProperty("change").GetBoolean());
        // The current server's playlists went out through the live exit device; no second tunnel was opened to it.
        Assert.Equal(4, harness.Exit.Requested.Count);
        Assert.Equal(
            [FictionalRelays.Near.Hostname, FictionalRelays.Far.Hostname],
            harness.Tunnels.Started.Select(relay => relay.Hostname));
        Assert.Equal(0, harness.Tunnels.Open);
        Assert.Equal(1, harness.Tunnels.MostOpen);
        Assert.Equal(harness.Resolvers.Created, harness.Resolvers.Disposed);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task AStreamRequest_StopsTheMeasurement_AndItsTunnels()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync(plugins: new ResolvingPlugins());
        harness.Resolvers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = await harness.SendAsync(HttpMethod.Post, harness.Token);
        await harness.Resolvers.Resolving.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        using var play = Play(harness, "https://site0.example.test/match");
        using var played = await harness.Client.SendAsync(play).WaitAsync(TimeSpan.FromSeconds(30));
        var measurement = await harness.ResultAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        Assert.Equal(HttpStatusCode.OK, played.StatusCode);
        Assert.Equal(VpnMeasurementStates.Cancelled, Text(measurement, "state"));
        Assert.Equal(VpnMeasurementReasons.PlaybackStarted, Text(measurement, "reason"));
        Assert.Equal(JsonValueKind.Null, measurement.GetProperty("recommended").ValueKind);
        Assert.Equal(0, harness.Tunnels.Open);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task TheOwner_CanStopIt()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Resolvers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = await harness.SendAsync(HttpMethod.Post, harness.Token);
        await harness.Resolvers.Resolving.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        using var again = await harness.SendAsync(HttpMethod.Post, harness.Token);
        using var stranger = await harness.SendAsync(HttpMethod.Delete, token: null);
        var running = harness.Measurement.Status!.State;
        using var stopped = await harness.SendAsync(HttpMethod.Delete, harness.Token);
        var measurement = await harness.ResultAsync();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, stranger.StatusCode);
        Assert.Equal(VpnMeasurementStates.Running, running);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
        Assert.Equal(VpnMeasurementReasons.StoppedByClient, Text(measurement, "reason"));
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-02")]
    public async Task SwitchingTheVpnOff_StopsTheMeasurement()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Resolvers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = await harness.SendAsync(HttpMethod.Post, harness.Token);
        await harness.Resolvers.Resolving.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        using var disabled = await harness.Client.PostAsJsonAsync("/vpn/disable", new { takeover = true });
        var measurement = await harness.ResultAsync();

        // Assert
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal(VpnMeasurementStates.Cancelled, Text(measurement, "state"));
        Assert.Equal(VpnMeasurementReasons.ExitChanged, Text(measurement, "reason"));
    }

    [Theory]
    [InlineData(null, 8, HttpStatusCode.Unauthorized, VpnMeasurementReasons.NotTheOwner)]
    [InlineData("wrong", 8, HttpStatusCode.Unauthorized, VpnMeasurementReasons.NotTheOwner)]
    [InlineData("owner", VpnExitMeasurement.MinSamples - 1, HttpStatusCode.Conflict, VpnMeasurementReasons.TooFewSamples)]
    [Trait("Protocol", "SRV-MSR-01")]
    public async Task ARefusedStart_SaysWhy_AndOpensNothing(string? who, int links, HttpStatusCode status, string error)
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync(links: links);

        // Act
        using var response = await harness.SendAsync(HttpMethod.Post, who == "owner" ? harness.Token : who);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Assert
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(error, Text(body, "error"));
        Assert.Null(harness.Measurement.Status);
        Assert.Empty(harness.Tunnels.Started);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-01")]
    public async Task WithoutALiveExit_NothingIsMeasured()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        using var disabled = await harness.Client.PostAsJsonAsync("/vpn/disable", new { takeover = true });

        // Act
        using var response = await harness.SendAsync(HttpMethod.Post, harness.Token);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        // Assert
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(VpnMeasurementReasons.ExitNotReady, Text(body, "error"));
    }

    [Fact]
    public async Task BeforeAnyMeasurement_TheStatusHasNone()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();

        // Act
        using var vpn = JsonDocument.Parse(await harness.Client.GetStringAsync("/vpn"));

        // Assert
        Assert.Equal(JsonValueKind.Null, vpn.RootElement.GetProperty("measurement").ValueKind);
    }
}
