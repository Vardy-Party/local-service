using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class StrategyPluginContractTests
{
    [Fact]
    public async Task FixturePlugin_RegisterStreamAndBegin_UseTheSingleBeginSignature()
    {
        StrategyPluginFixtureSink.Reset();
        LoadFixture(operation: "fixture", beginParameterCount: 8);

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var provider = services.BuildServiceProvider();
        StrategyPlugins.Register(services, provider.GetRequiredService<IConfiguration>());
        Assert.True(StrategyPluginFixtureSink.RegisterCount >= 1);

        using (StrategyPlugins.Begin(provider, "fixture", "https://dns.example/dns-query", "socks5://phone"))
        {
        }

        Assert.NotNull(StrategyPluginFixtureSink.BeginArgs);
        Assert.Equal(8, StrategyPluginFixtureSink.BeginArgs!.Length);
        Assert.Same(provider, StrategyPluginFixtureSink.BeginArgs[0]);
        Assert.Equal("https://dns.example/dns-query", StrategyPluginFixtureSink.BeginArgs[1]);
        Assert.Equal("socks5://phone", StrategyPluginFixtureSink.BeginArgs[2]);
        Assert.Equal(PhonePathBudget.ChipWait, StrategyPluginFixtureSink.BeginArgs[3]);
        Assert.Equal(PhonePathBudget.PlaylistWait, StrategyPluginFixtureSink.BeginArgs[4]);
        Assert.Equal(PhonePathBudget.SegmentWait, StrategyPluginFixtureSink.BeginArgs[5]);
        Assert.Equal(PhonePathBudget.WarmPlaylistWait, StrategyPluginFixtureSink.BeginArgs[6]);
        Assert.Equal(PhonePathBudget.WarmSegmentWait, StrategyPluginFixtureSink.BeginArgs[7]);

        var events = new List<object>();
        await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/match", CancellationToken.None))
        {
            events.Add(item);
        }

        Assert.Equal(["playlist"], events.Cast<string>());
        Assert.Contains("https://example.test/match", StrategyPluginFixtureSink.StreamPages);
    }

    [Fact]
    public async Task StreamAsync_CompilerGeneratedClassIterator_YieldsEveryEvent()
    {
        var provider = FixtureProvider();

        var types = new List<string>();
        await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/iterator", CancellationToken.None))
        {
            types.Add(StrategyPlugins.EventType(item));
        }

        Assert.Equal(["chips", "playlist"], types);
    }

    [Fact]
    public async Task StreamAsync_CompilerGeneratedStructIterator_YieldsBoxedEvents()
    {
        var provider = FixtureProvider();

        var events = new List<object>();
        await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/structs", CancellationToken.None))
        {
            events.Add(item);
        }

        Assert.Equal(["chips", "playlist"], events.Select(StrategyPlugins.EventType));
        Assert.All(events, item => Assert.IsType<StrategyPluginFixtureSink.FixtureStructEvent>(item));
    }

    [Fact]
    public async Task StreamAsync_WhenIteratorThrowsMidStream_SurfacesTheOriginalExceptionAndDisposes()
    {
        var provider = FixtureProvider();
        var before = Volatile.Read(ref StrategyPluginFixtureSink.IteratorDisposals);

        var seen = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/throws", CancellationToken.None))
            {
                seen.Add(StrategyPlugins.EventType(item));
            }
        });

        Assert.Equal("fixture failed mid-iteration", error.Message);
        Assert.Equal(["chips"], seen);
        Assert.Equal(before + 1, Volatile.Read(ref StrategyPluginFixtureSink.IteratorDisposals));
    }

    [Fact]
    public async Task StreamAsync_WhenCancelledMidStream_StopsAndDisposesTheIterator()
    {
        var provider = FixtureProvider();
        var before = Volatile.Read(ref StrategyPluginFixtureSink.IteratorDisposals);
        using var cts = new CancellationTokenSource();

        var seen = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/waits", cts.Token))
            {
                seen.Add(StrategyPlugins.EventType(item));
                cts.Cancel();
            }
        });

        Assert.Equal(["chips"], seen);
        Assert.Equal(before + 1, Volatile.Read(ref StrategyPluginFixtureSink.IteratorDisposals));
    }

    [Fact]
    public async Task StreamAsync_WhenPluginReturnsSomethingElse_NamesTheOperationAndType()
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/not-enumerable", CancellationToken.None))
            {
            }
        });

        Assert.Contains("fixture StreamAsync", error.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(StrategyPluginFixtureSink.FixtureEvent), error.Message, StringComparison.Ordinal);
        Assert.Contains("IAsyncEnumerable", error.Message, StringComparison.Ordinal);
    }

    private static IServiceProvider FixtureProvider()
    {
        StrategyPluginFixtureSink.Reset();
        LoadFixture(operation: "fixture", beginParameterCount: 8);
        return new ServiceCollection().BuildServiceProvider();
    }

    [Fact]
    public void Begin_WhenPluginArityDiffers_ThrowsBeforeInvoke()
    {
        LoadFixture(operation: "fixture-short", beginParameterCount: 3);
        var provider = new ServiceCollection().BuildServiceProvider();
        var error = Assert.Throws<InvalidOperationException>(() =>
            StrategyPlugins.Begin(provider, "fixture-short", null, null));
        Assert.Contains("Begin must be Begin(", error.Message, StringComparison.Ordinal);
    }

    private static void LoadFixture(string operation, int beginParameterCount)
    {
        var assemblyName = "VardyParty.LocalService.FixturePlugin." + operation;
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == assemblyName))
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), assemblyName + ".dll");
        Emit(path, assemblyName, operation, beginParameterCount);
        AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private static void Emit(string path, string assemblyName, string operation, int beginParameterCount)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("main");
        var type = module.DefineType(
            "VardyParty.LocalService.Plugins.LocalServicePluginEntry",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

        var operationField = type.DefineField("Operation", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal);
        operationField.SetConstant(operation);
        var strategyField = type.DefineField("StrategyId", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal);
        strategyField.SetConstant(operation);

        var register = type.DefineMethod(
            "Register",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(void),
            [typeof(IServiceCollection), typeof(IConfiguration)]);
        var registerIl = register.GetILGenerator();
        registerIl.Emit(OpCodes.Ldarg_0);
        registerIl.Emit(OpCodes.Ldarg_1);
        registerIl.Emit(OpCodes.Call, typeof(StrategyPluginFixtureSink).GetMethod(nameof(StrategyPluginFixtureSink.Register))!);
        registerIl.Emit(OpCodes.Ret);

        if (beginParameterCount == 8)
        {
            var begin = type.DefineMethod(
                "Begin",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(IDisposable),
                [
                    typeof(IServiceProvider),
                    typeof(string),
                    typeof(string),
                    typeof(TimeSpan?),
                    typeof(TimeSpan?),
                    typeof(TimeSpan?),
                    typeof(TimeSpan?),
                    typeof(TimeSpan?)
                ]);
            var beginIl = begin.GetILGenerator();
            for (var i = 0; i < 8; i++)
            {
                beginIl.Emit(OpCodes.Ldarg, i);
            }

            beginIl.Emit(OpCodes.Call, typeof(StrategyPluginFixtureSink).GetMethod(nameof(StrategyPluginFixtureSink.Begin))!);
            beginIl.Emit(OpCodes.Ret);

            var stream = type.DefineMethod(
                "StreamAsync",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(object),
                [typeof(IServiceProvider), typeof(string), typeof(CancellationToken)]);
            var streamIl = stream.GetILGenerator();
            streamIl.Emit(OpCodes.Ldarg_0);
            streamIl.Emit(OpCodes.Ldarg_1);
            streamIl.Emit(OpCodes.Ldarg_2);
            streamIl.Emit(OpCodes.Call, typeof(StrategyPluginFixtureSink).GetMethod(nameof(StrategyPluginFixtureSink.Stream))!);
            streamIl.Emit(OpCodes.Ret);
        }
        else
        {
            var begin = type.DefineMethod(
                "Begin",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(IDisposable),
                [typeof(IServiceProvider), typeof(string), typeof(string)]);
            var beginIl = begin.GetILGenerator();
            beginIl.Emit(OpCodes.Ldnull);
            beginIl.Emit(OpCodes.Ret);
        }

        type.CreateType();
        using var file = File.Create(path);
        assembly.Save(file);
    }
}

public static class StrategyPluginFixtureSink
{
    public static int RegisterCount { get; private set; }
    public static object?[]? BeginArgs { get; private set; }
    public static List<string> StreamPages { get; } = [];

    public static void Reset()
    {
        RegisterCount = 0;
        BeginArgs = null;
        StreamPages.Clear();
    }

    public static void Register(IServiceCollection services, IConfiguration configuration) => RegisterCount++;

    public static IDisposable Begin(
        IServiceProvider services,
        string? dnsOverHttps,
        string? proxy,
        TimeSpan? chipWait,
        TimeSpan? playlistWait,
        TimeSpan? segmentWait,
        TimeSpan? warmPlaylistWait,
        TimeSpan? warmSegmentWait)
    {
        BeginArgs =
        [
            services,
            dnsOverHttps,
            proxy,
            chipWait,
            playlistWait,
            segmentWait,
            warmPlaylistWait,
            warmSegmentWait
        ];
        return new Marker();
    }

    public static int IteratorDisposals;

    /// <summary>
    /// Returns object on purpose: a real plugin's static return type is IAsyncEnumerable of its own event type.
    /// The host only ever sees the runtime object, which for the iterator cases is the compiler-generated class.
    /// </summary>
    public static object Stream(
        IServiceProvider services,
        string pageUrl,
        CancellationToken cancellationToken)
    {
        StreamPages.Add(pageUrl);
        return pageUrl switch
        {
            var url when url.EndsWith("/iterator", StringComparison.Ordinal) => ClassEvents(cancellationToken),
            var url when url.EndsWith("/structs", StringComparison.Ordinal) => StructEvents(cancellationToken),
            var url when url.EndsWith("/throws", StringComparison.Ordinal) => Throws(cancellationToken),
            var url when url.EndsWith("/waits", StringComparison.Ordinal) => Waits(cancellationToken),
            var url when url.EndsWith("/not-enumerable", StringComparison.Ordinal) => new FixtureEvent("nope"),
            _ => new OneShot("playlist")
        };
    }

    public sealed record FixtureEvent(string Type);

    public readonly record struct FixtureStructEvent(string Type, int Sequence);

    // Real compiler-generated async iterators: the generated classes implement
    // GetAsyncEnumerator, MoveNextAsync and Current as private explicit members.
    private static async IAsyncEnumerable<FixtureEvent> ClassEvents(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new FixtureEvent("chips");
        await Task.Yield();
        yield return new FixtureEvent("playlist");
    }

    private static async IAsyncEnumerable<FixtureStructEvent> StructEvents(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return new FixtureStructEvent("chips", 1);
        await Task.Yield();
        yield return new FixtureStructEvent("playlist", 2);
    }

    private static async IAsyncEnumerable<FixtureEvent> Throws(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            yield return new FixtureEvent("chips");
            await Task.Yield();
            throw new InvalidOperationException("fixture failed mid-iteration");
        }
        finally
        {
            Interlocked.Increment(ref IteratorDisposals);
        }
    }

    private static async IAsyncEnumerable<FixtureEvent> Waits(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            yield return new FixtureEvent("chips");
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield return new FixtureEvent("never");
        }
        finally
        {
            Interlocked.Increment(ref IteratorDisposals);
        }
    }

    private sealed class OneShot(string value) : IAsyncEnumerable<object>
    {
        public IAsyncEnumerator<object> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(value);

        private sealed class Enumerator(string value) : IAsyncEnumerator<object>
        {
            private bool _done;
            public object Current { get; private set; } = value;

            public ValueTask<bool> MoveNextAsync()
            {
                if (_done)
                {
                    return new ValueTask<bool>(false);
                }

                _done = true;
                return new ValueTask<bool>(true);
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class Marker : IDisposable
    {
        public void Dispose()
        {
        }
    }
}
