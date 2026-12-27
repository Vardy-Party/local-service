using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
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
    public async Task ATunnelThatFaultsWhileClosing_DoesNotEndTheRun()
    {
        // Arrange
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Tunnels.FailingToClose.Add(FictionalRelays.Near.Hostname);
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
    public async Task ShuttingTheHostDown_ClosesTheTunnel()
    {
        // Arrange: held while the first other server is being measured.
        await using var harness = await VpnMeasurementHarness.StartAsync();
        harness.Resolvers.Hold = NewHold();
        harness.Resolvers.HoldFrom = 2;
        var measurement = harness.Measurement;
        Assert.Null(measurement.TryStart(harness.Connection, harness.Token));
        await harness.Resolvers.Held.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var openBefore = harness.Tunnels.Open;

        // Act
        await harness.Factory.DisposeAsync();
        // The test host may return before the service's own thread has finished disposing it.
        await measurement.Running.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the resolver never answers, so only the shutdown can have ended the run.
        Assert.Equal(1, openBefore);
        Assert.Equal(0, harness.Tunnels.Open);
    }
}

/// <summary>The <c>wireproxy</c> program and its config never outlive what uses them.</summary>
public sealed class VpnMeasurementTunnelLifetimeTests : IDisposable
{
    private const string Conf = "[Interface]\nPrivateKey = fictional-private-key\nAddress = 10.64.0.2/32\n";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vardy-measure-test", Guid.NewGuid().ToString("N"));
    private readonly List<Process> _children = [];

    public VpnMeasurementTunnelLifetimeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        foreach (var child in _children)
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
                child.WaitForExit(5000);
            }

            child.Dispose();
        }

        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>A program of this test's own that runs for a minute.</summary>
    private Process Sleeper()
    {
        var start = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") : new ProcessStartInfo("sleep", "60");
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        var child = Process.Start(start)!;
        _children.Add(Process.GetProcessById(child.Id));
        _ = _children[^1].SafeHandle;
        return child;
    }

    // Unit
    [Fact]
    public async Task WhenTheConfigCannotBeDeleted_TheProgramIsStopped()
    {
        // Arrange
        var tunnels = new WireproxyMeasurementTunnels("unused", _directory)
        {
            Launch = _ => Sleeper(),
            WaitForPort = (_, _, _) => Task.CompletedTask,
            DeleteConfig = _ => throw new IOException("fictional: the file is held open")
        };

        // Act
        var fault = await Record.ExceptionAsync(() => tunnels.StartAsync(Conf, FictionalRelays.Near, CancellationToken.None));

        // Assert
        Assert.IsType<IOException>(fault);
        Assert.True(Assert.Single(_children).WaitForExit(5000));
    }

    [Fact]
    public async Task APortSomethingElseAnswers_IsNotTakenForTheProgram()
    {
        // Arrange
        await using var other = new FakeInternet(_ => "");
        var child = Sleeper();
        child.Kill(entireProcessTree: true);
        Assert.True(child.WaitForExit(5000));

        // Act
        var fault = await Record.ExceptionAsync(
            () => WireproxyMeasurementTunnels.WaitForPortAsync(new Uri(other.ProxyUrl).Port, child, CancellationToken.None));

        // Assert
        Assert.IsType<InvalidOperationException>(fault);
        child.Dispose();
    }

    // Business rules
    [Fact]
    public void AtStart_ARecordedProgramIsEnded_AndItsConfigRemoved()
    {
        // Arrange
        var left = Sleeper();
        WireproxyMeasurementTunnels.Record(Path.Combine(_directory, "measure-a.pid"), left);
        File.WriteAllText(Path.Combine(_directory, "measure-a.conf"), Conf);
        File.WriteAllText(Path.Combine(_directory, "vpn-profile.dat"), "sealed");
        var tunnels = new WireproxyMeasurementTunnels("unused", _directory);

        // Act
        tunnels.RemoveLeftovers();

        // Assert
        Assert.True(_children[0].WaitForExit(5000));
        Assert.Equal(["vpn-profile.dat"], Directory.GetFiles(_directory).Select(Path.GetFileName));
        left.Dispose();
    }

    [Fact]
    public void AtStart_AProcessThatOnlyReusesTheId_IsLeftAlone()
    {
        // Arrange
        using var other = Sleeper();
        var earlier = other.StartTime.ToUniversalTime().AddHours(-1).Ticks;
        File.WriteAllText(Path.Combine(_directory, "measure-b.pid"), $"{other.Id} {earlier}");
        var tunnels = new WireproxyMeasurementTunnels("unused", _directory);

        // Act
        tunnels.RemoveLeftovers();

        // Assert
        Assert.False(other.HasExited);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public void OnWindows_TheProgramEndsWhenItsJobCloses()
    {
        // Arrange: the job closes with the service's last handle to it, which is what a crash does.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var child = Sleeper();
        var job = ChildProcessLifetime.CreateKillOnCloseJob()!;
        var assigned = ChildProcessLifetime.Assign(job, child);

        // Act
        job.Dispose();

        // Assert
        Assert.True(assigned);
        Assert.True(child.WaitForExit(5000));
    }

    // End to end
    [Fact]
    public void StartingTheHost_RemovesAConfigAnEarlierRunLeft()
    {
        // Arrange
        var leftover = Path.Combine(_directory, "measure-c.conf");
        File.WriteAllText(leftover, Conf);
        using var factory = new LocalServiceWebApplicationFactory().WithWebHostBuilder(builder =>
            builder.UseSetting("Vpn:ProfilePath", Path.Combine(_directory, "vpn-profile.dat")));

        // Act
        using var client = factory.CreateClient();

        // Assert
        Assert.False(File.Exists(leftover));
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
