using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VardyParty.LocalService.Compute;
using Xunit;

namespace VardyParty.LocalService.Tests;

/// <summary>Faults, races and fairness of a measurement (local-service #94).</summary>
public sealed class VpnExitMeasurementFaultTests
{
    private static TaskCompletionSource NewHold() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Business rules
    [Fact]
    public async Task ACloseTheExitDoesNotConfirm_DoesNotEndTheRun()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Hub.MeasureCloseTimeout = TimeSpan.FromMilliseconds(500);
        harness.Tunnels.Unconfirmed.Add(FictionalRelays.Near.Hostname);
        harness.Tunnels.Readable[FictionalRelays.Far.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(VpnMeasurementStates.Done, harness.Measurement.Status!.State);
        Assert.Equal([0, 0, 8], harness.Measurement.Status.Results.Select(result => result.Readable));
    }

    [Fact]
    public async Task NoMoreLinksResolveAtOnce_ThanTheExitDeviceBears()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(2, harness.Resolvers.MostAtOnce);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-05")]
    public async Task ABlockedHost_IsRefusedThroughEveryServer_NotOnlyTheCurrentOne()
    {
        // Arrange: a tracker host the live path's proxy never dials.
        await using var harness = await VpnMeasurementHarness.StartAsync(currentReads: 8);
        harness.Resolvers.PlaylistHost = "stats.google-analytics.com";
        harness.Tunnels.Readable[FictionalRelays.Near.Hostname] = 8;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.All(harness.Measurement.Status!.Results, result => Assert.Equal(0, result.Readable));
        Assert.Empty(harness.Tunnels.Requested);
        Assert.Empty(harness.Exit.Requested);
    }

    [Fact]
    [Trait("Protocol", "SRV-MSR-03")]
    public async Task WhenTheExitMovesDuringARun_NoFurtherTunnelIsOpened()
    {
        // Arrange: after the first tunnel the exit is on the server that would be tried next.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Probe.Hostname = () => harness.Tunnels.Started.IsEmpty ? FictionalRelays.Current.Hostname : FictionalRelays.Far.Hostname;

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(VpnMeasurementStates.Cancelled, harness.Measurement.Status!.State);
        Assert.Equal(VpnMeasurementReasons.ExitChanged, harness.Measurement.Status.Reason);
        Assert.Equal([FictionalRelays.Near.Hostname], harness.Tunnels.Started.Select(relay => relay.Hostname));
        Assert.Equal(0, harness.Tunnels.Open);
    }

    [Theory]
    [InlineData(3, VpnMeasurementStates.Done, true)]
    [InlineData(2, VpnMeasurementStates.Cancelled, false)]
    [Trait("Protocol", "SRV-MSR-06")]
    public async Task ARunThatRunsOutOfTime_RecommendsFromWhatItFinished(int heldFrom, string state, bool recommends)
    {
        // Arrange: the resolver for the held server never answers. The current server is the first.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.Readable[FictionalRelays.Near.Hostname] = 8;
        harness.Resolvers.Hold = NewHold();
        harness.Resolvers.HoldFrom = heldFrom;
        harness.Measurement.TimeLimit = TimeSpan.FromSeconds(8);

        // Act
        await harness.MeasureAsync();

        // Assert
        var status = harness.Measurement.Status!;
        Assert.Equal((state, VpnMeasurementReasons.TimedOut), (status.State, status.Reason));
        Assert.Equal(recommends, status.Recommendation?.Relay.Hostname == FictionalRelays.Near.Hostname);
        Assert.Equal(0, harness.Tunnels.Open);
    }

    // Unit
    [Fact]
    public async Task APlayRequestThatArrivesAsARunEnds_IsNotFailed()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        Exception? fault = null;
        var released = 0;
        harness.Measurement.RunReleased = () =>
        {
            released++;
            fault = Record.Exception(() => harness.Measurement.Playback().Dispose());
        };

        // Act
        await harness.MeasureAsync();

        // Assert
        Assert.Equal(1, released);
        Assert.Null(fault);
    }

    [Fact]
    public async Task APlayRequest_DoesNotWaitForTheRunToUnwind()
    {
        // Arrange: stopping the run has a callback that takes until the test lets it go.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        using var letGo = new ManualResetEventSlim();
        harness.Resolvers.Hold = NewHold();
        harness.Resolvers.OnResolve = token => token.Register(() => letGo.Wait(TimeSpan.FromSeconds(30)));
        Assert.Null(harness.Measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        var played = Task.Run(() => harness.Measurement.Playback().Dispose());
        var first = await Task.WhenAny(played, Task.Delay(TimeSpan.FromSeconds(10)));
        letGo.Set();
        await played;
        await harness.ResultAsync();

        // Assert
        Assert.Same(played, first);
    }

    // End to end
    [Fact]
    public async Task ShuttingTheHostDown_EndsTheRun()
    {
        // Arrange: held while the first other server is being measured.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Resolvers.Hold = NewHold();
        harness.Resolvers.HoldFrom = 2;
        var measurement = harness.Measurement;
        Assert.Null(measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Act
        await harness.Factory.DisposeAsync();
        // The test host may return before the service's own thread has finished disposing it.
        await measurement.Running.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the resolver never answers, so only the shutdown can have ended the run.
        Assert.Equal(VpnMeasurementStates.Cancelled, measurement.Status!.State);
    }
}

/// <summary>What a carrier does with a measurement tunnel's streams, over a socket that records its sends.</summary>
public sealed class VpnMeasurementCarrierTests
{
    // Unit
    [Fact]
    public async Task DataIntoAMeasurementTunnel_IsSentUncancellable_SoStoppingCannotDropTheCarrier()
    {
        // Arrange
        var socket = new AnsweringSocket();
        var carrier = new VpnClientTunnel { CanMeasure = true };
        carrier.Bind(socket);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var receiving = carrier.ReceiveLoopAsync(stop.Token);
        var (measure, _) = await carrier.OpenMeasureAsync("key", "192.0.2.9:51820", TimeSpan.FromSeconds(10), stop.Token);
        var stream = await carrier.OpenThroughAsync(measure, "cdn.example.test", 443, TimeSpan.FromSeconds(10), stop.Token);

        // Act
        await stream.WriteAsync(new byte[] { 1, 2, 3 }, stop.Token);

        // Assert
        Assert.False(Assert.Single(socket.DataSends).CanBeCanceled);
        socket.Close();
        await receiving;
    }

    /// <summary>A carrier socket that answers <c>measure-open</c> and <c>open</c> itself.</summary>
    private sealed class AnsweringSocket : WebSocket
    {
        private readonly Channel<byte[]?> _incoming = Channel.CreateUnbounded<byte[]?>();

        public ConcurrentQueue<CancellationToken> DataSends { get; } = new();

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => WebSocketState.Open;

        public override string? SubProtocol => null;

        public void Close() => _incoming.Writer.TryWrite(null);

        public override Task SendAsync(
            ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Binary)
            {
                DataSends.Enqueue(cancellationToken);
                return Task.CompletedTask;
            }

            using var frame = JsonDocument.Parse(buffer.AsMemory());
            var id = frame.RootElement.GetProperty("id").GetInt32();
            var answer = frame.RootElement.GetProperty("t").GetString() switch
            {
                "measure-open" => "measure-opened",
                "open" => "opened",
                _ => null
            };
            if (answer is not null)
            {
                _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(new { t = answer, id }));
            }

            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var next = await _incoming.Reader.ReadAsync(cancellationToken);
            if (next is null)
            {
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            next.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(next.Length, WebSocketMessageType.Text, true);
        }

        public override void Abort()
        {
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;

        public override void Dispose()
        {
        }
    }
}

/// <summary>The real resolver over a stand-in plugin entry, loaded as a plugin pack is.</summary>
public sealed class VpnSampleResolverTests
{
    private const string Operation = "fixture-sample";

    private static void LoadPlugin()
    {
        var assemblyName = "VardyParty.LocalService.FixturePlugin." + Operation;
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == assemblyName))
        {
            return;
        }

        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("main").DefineType(
            "VardyParty.LocalService.Plugins.LocalServicePluginEntry",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
        type.DefineField("Operation", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal)
            .SetConstant(Operation);
        Forward(type, "Register", typeof(void), [typeof(IServiceCollection), typeof(IConfiguration)]);
        Forward(type, "ResolveAsync", typeof(Task<object>),
        [
            typeof(IServiceProvider), typeof(string), typeof(string), typeof(string), typeof(string), typeof(string),
            typeof(CancellationToken)
        ]);
        Forward(type, "DisposeAsync", typeof(Task), [typeof(IServiceProvider)]);
        type.CreateType();

        var path = Path.Combine(Path.GetTempPath(), $"{assemblyName}.{Guid.NewGuid():N}.dll");
        assembly.Save(path);
        AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private static void Forward(TypeBuilder type, string name, Type returns, Type[] parameters)
    {
        var il = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, returns, parameters).GetILGenerator();
        for (short i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i);
        }

        il.Emit(OpCodes.Call, typeof(VpnSamplePluginSink).GetMethod(name)!);
        il.Emit(OpCodes.Ret);
    }

    // Unit
    [Fact]
    public async Task TheResolver_AsksItsOwnCopyOfThePluginThroughTheGivenProxy_AndDisposesIt()
    {
        // Arrange
        LoadPlugin();
        var resolvers = new PluginSampleResolvers(new ConfigurationBuilder().Build(), NullLoggerFactory.Instance, Operation);
        using var host = new ServiceCollection().BuildServiceProvider();
        var sample = new VpnExitSample("https://site0.example.test/match", "Chip");

        // Act
        VpnResolvedStream? stream;
        await using (var resolver = resolvers.Create(host))
        {
            stream = await resolver.ResolveAsync(sample, "http://127.0.0.1:40000", CancellationToken.None);
        }

        // Assert
        Assert.Equal("https://cdn.example.test/live.m3u8", stream!.Url);
        Assert.Equal("https://page.example.test/", stream.Headers["referer"]);
        var call = Assert.Single(VpnSamplePluginSink.Resolved);
        Assert.Equal((sample.Url, sample.Stream, "http://127.0.0.1:40000"), (call.Url, call.Stream, call.Proxy));
        Assert.NotSame(host, call.Services);
        Assert.True(call.Own.Disposed);
    }
}

/// <summary>What the stand-in plugin entry forwards to. Public: the emitted assembly calls it.</summary>
public static class VpnSamplePluginSink
{
    public static ConcurrentQueue<(IServiceProvider Services, Mark Own, string Url, string? Stream, string? Proxy)> Resolved { get; } = new();

    public static void Register(IServiceCollection services, IConfiguration configuration) => services.AddSingleton(new Mark());

    public static Task<object> ResolveAsync(
        IServiceProvider services, string url, string? stream, string? dnsOverHttps, string? proxy, string? connectionId,
        CancellationToken cancellationToken)
    {
        Resolved.Enqueue((services, services.GetRequiredService<Mark>(), url, stream, proxy));
        return Task.FromResult<object>(new
        {
            Url = "https://cdn.example.test/live.m3u8",
            RequestHeaders = new Dictionary<string, string> { ["Referer"] = "https://page.example.test/" }
        });
    }

    // Once loaded, the host's own register and dispose reach this entry too, from any test: neither may throw.
    public static Task DisposeAsync(IServiceProvider services)
    {
        if (services.GetService<Mark>() is { } mark)
        {
            mark.Disposed = true;
        }

        return Task.CompletedTask;
    }

    public sealed class Mark
    {
        public bool Disposed { get; set; }
    }
}
