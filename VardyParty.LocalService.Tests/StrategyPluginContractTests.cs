using System.Collections.Concurrent;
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

        using (StrategyPlugins.Begin(provider, "fixture", "https://dns.example/dns-query", "socks5://phone", phonePath: true))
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
    public void Begin_WithAProxyThatIsNotThePairedPhone_HandsTheProxyAndLeavesThePluginsOwnWaits()
    {
        // Arrange
        var provider = FixtureProvider();

        // Act
        using var scope = StrategyPlugins.Begin(provider, "fixture", null, "http://127.0.0.1:9", phonePath: false);

        // Assert
        Assert.Equal("http://127.0.0.1:9", StrategyPluginFixtureSink.BeginArgs![2]);
        Assert.All(StrategyPluginFixtureSink.BeginArgs.Skip(3), Assert.Null);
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
        const string url = "https://example.test/mid-stream/throws";
        var provider = FixtureProvider();

        var seen = new List<string>();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", url, CancellationToken.None))
            {
                seen.Add(StrategyPlugins.EventType(item));
            }
        });

        Assert.Equal("fixture failed mid-iteration", error.Message);
        Assert.Equal(["chips"], seen);
        Assert.Equal(1, StrategyPluginFixtureSink.DisposalsOf(url));
    }

    [Fact]
    public async Task StreamAsync_WhenCancelledMidStream_StopsAndDisposesTheIterator()
    {
        const string url = "https://example.test/cancelled/waits";
        var provider = FixtureProvider();
        using var cts = new CancellationTokenSource();

        var seen = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", url, cts.Token))
            {
                seen.Add(StrategyPlugins.EventType(item));
                cts.Cancel();
            }
        });

        Assert.Equal(["chips"], seen);
        Assert.Equal(1, StrategyPluginFixtureSink.DisposalsOf(url));
    }

    [Fact]
    public async Task StreamAsync_WhenTheConsumerStopsEarly_DisposesTheIterator()
    {
        // The normal /v2 abort: the consumer leaves after the first event, nothing throws inside the iterator.
        const string url = "https://example.test/early-exit/early";
        var provider = FixtureProvider();

        var seen = new List<string>();
        await foreach (var item in StrategyPlugins.StreamAsync(provider, "fixture", url, CancellationToken.None))
        {
            seen.Add(StrategyPlugins.EventType(item));
            break;
        }

        Assert.Equal(["chips"], seen);
        Assert.Equal(1, StrategyPluginFixtureSink.DisposalsOf(url));
    }

    [Fact]
    public async Task StreamAsync_WhenPluginThrowsSynchronously_SurfacesTheOriginalException()
    {
        var provider = FixtureProvider();

        // Assert.ThrowsAsync<T> matches the exact type, so a TargetInvocationException would fail it.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/throws-sync", CancellationToken.None))
            {
            }
        });

        Assert.Equal("fixture failed before streaming", error.Message);
    }

    [Fact]
    public async Task StreamAsync_WhenPluginReturnsNull_ThrowsAClearError()
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/null", CancellationToken.None))
            {
            }
        });

        Assert.Contains("fixture StreamAsync returned null", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_WhenAnEventIsNull_ThrowsAClearError()
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/null-event", CancellationToken.None))
            {
            }
        });

        Assert.Contains("fixture StreamAsync yielded a null event", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_WhenTheTypeImplementsTwoAsyncEnumerables_ThrowsAClearError()
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in StrategyPlugins.StreamAsync(provider, "fixture", "https://example.test/two-interfaces", CancellationToken.None))
            {
            }
        });

        Assert.Contains("more than once", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Register")]
    [InlineData("GetPlugin")]
    [InlineData("Begin")]
    [InlineData("ApplyDnsAsync")]
    [InlineData("DisposeAsync")]
    public async Task EntryPoints_WhenThePluginThrows_SurfaceTheOriginalException(string entryPoint)
    {
        var provider = FixtureProvider();
        using var failure = StrategyPluginFixtureSink.FailOn(entryPoint);

        // Assert.Throws<T> matches the exact type, so a TargetInvocationException would fail it.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            switch (entryPoint)
            {
                case "Register":
                    StrategyPlugins.Register(new ServiceCollection(), new ConfigurationBuilder().Build());
                    break;
                case "GetPlugin":
                    StrategyPlugins.Find(provider, "fixture");
                    break;
                case "Begin":
                    StrategyPlugins.Begin(provider, "fixture", null, null, phonePath: false).Dispose();
                    break;
                case "ApplyDnsAsync":
                    await StrategyPlugins.ApplyDnsAsync(provider, "https://dns.example/dns-query");
                    break;
                default:
                    await StrategyPlugins.DisposeAsync(provider);
                    break;
            }
        });

        Assert.Equal($"fixture {entryPoint} failed", error.Message);
    }

    [Fact]
    public async Task ResolveAsync_ReturnsTheResultOfTheReturnedTask()
    {
        var provider = FixtureProvider();

        var result = await StrategyPlugins.ResolveAsync(provider, "fixture", "https://example.test/ok");

        Assert.Equal("resolved", StrategyPlugins.EventType(result));
    }

    [Fact]
    public async Task ResolveAsync_WhenPluginThrowsSynchronously_SurfacesTheOriginalException()
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StrategyPlugins.ResolveAsync(provider, "fixture", "https://example.test/throws-sync"));

        Assert.Equal("fixture failed before resolving", error.Message);
    }

    [Theory]
    [InlineData("not-a-task", "did not return a Task")]
    [InlineData("no-result", "has no Result")]
    [InlineData("null-result", "returned a null result")]
    public async Task ResolveAsync_WhenPluginReturnsTheWrongShape_ThrowsAClearError(string route, string expected)
    {
        var provider = FixtureProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StrategyPlugins.ResolveAsync(provider, "fixture", "https://example.test/" + route));

        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
        Assert.Contains("ResolveAsync", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EventType_WhenTheEventHasNoStringType_ThrowsAClearError()
    {
        Assert.Equal("chips", StrategyPlugins.EventType(new StrategyPluginFixtureSink.FixtureEvent("chips")));

        var error = Assert.Throws<InvalidOperationException>(() => StrategyPlugins.EventType(new { Type = 5 }));

        Assert.Contains("string Type property", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TimingsTotal_ReadsALongTotalAndIsNullForAnythingElse()
    {
        Assert.Equal(42L, StrategyPlugins.TimingsTotal(new { Timings = new { Total = 42L } }));
        Assert.Null(StrategyPlugins.TimingsTotal(new { Timings = (object?)null }));
        Assert.Null(StrategyPlugins.TimingsTotal(new { Timings = new { Total = 42 } }));
        Assert.Null(StrategyPlugins.TimingsTotal(new { Timings = new { Other = 1L } }));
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
            StrategyPlugins.Begin(provider, "fixture-short", null, null, phonePath: false));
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

    private static void Forward(TypeBuilder type, string name, Type returnType, Type[] parameters, string sinkMethod)
    {
        var method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static, returnType, parameters);
        var il = method.GetILGenerator();
        for (var i = 0; i < parameters.Length; i++)
        {
            il.Emit(OpCodes.Ldarg, i);
        }

        il.Emit(OpCodes.Call, typeof(StrategyPluginFixtureSink).GetMethod(sinkMethod)!);
        il.Emit(OpCodes.Ret);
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

            Forward(type, "GetPlugin", typeof(object), [typeof(IServiceProvider)], nameof(StrategyPluginFixtureSink.GetPlugin));
            Forward(type, "ApplyDnsAsync", typeof(Task), [typeof(IServiceProvider), typeof(string)], nameof(StrategyPluginFixtureSink.ApplyDnsAsync));
            Forward(type, "DisposeAsync", typeof(Task), [typeof(IServiceProvider)], nameof(StrategyPluginFixtureSink.DisposeAsync));
            Forward(type, "ResolveAsync", typeof(object), [typeof(IServiceProvider), typeof(string)], nameof(StrategyPluginFixtureSink.Resolve));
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
        _failOn = null;
    }

    private static volatile string? _failOn;

    /// <summary>Makes the named plugin entry point throw until the returned scope is disposed.</summary>
    public static IDisposable FailOn(string entryPoint)
    {
        _failOn = entryPoint;
        return new Scope();
    }

    private static void Guard(string entryPoint)
    {
        if (string.Equals(_failOn, entryPoint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"fixture {entryPoint} failed");
        }
    }

    private sealed class Scope : IDisposable
    {
        public void Dispose() => _failOn = null;
    }

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        Guard("Register");
        RegisterCount++;
    }

    public static object GetPlugin(IServiceProvider services)
    {
        Guard("GetPlugin");
        return "plugin";
    }

    public static Task ApplyDnsAsync(IServiceProvider services, string? template)
    {
        Guard("ApplyDnsAsync");
        return Task.CompletedTask;
    }

    public static Task DisposeAsync(IServiceProvider services)
    {
        Guard("DisposeAsync");
        return Task.CompletedTask;
    }

    public static object Resolve(IServiceProvider services, string pageUrl)
    {
        return pageUrl switch
        {
            var url when url.EndsWith("/throws-sync", StringComparison.Ordinal) =>
                throw new InvalidOperationException("fixture failed before resolving"),
            var url when url.EndsWith("/not-a-task", StringComparison.Ordinal) => new FixtureEvent("nope"),
            // A plain Task: Task.CompletedTask is a Task<VoidTaskResult> on current runtimes and would not show the plain shape.
            var url when url.EndsWith("/no-result", StringComparison.Ordinal) => Task.Run(static () => { }),
            var url when url.EndsWith("/null-result", StringComparison.Ordinal) => Task.FromResult<FixtureEvent?>(null),
            _ => Task.FromResult(new FixtureEvent("resolved"))
        };
    }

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
        Guard("Begin");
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

    private static readonly ConcurrentDictionary<string, int> Disposals = new();

    /// <summary>Iterator finally blocks that ran for one page URL; each test uses its own URL, so counts never mix.</summary>
    public static int DisposalsOf(string pageUrl) => Disposals.GetValueOrDefault(pageUrl);

    private static void Disposed(string pageUrl) => Disposals.AddOrUpdate(pageUrl, 1, static (_, count) => count + 1);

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
            var url when url.EndsWith("/throws-sync", StringComparison.Ordinal) =>
                throw new InvalidOperationException("fixture failed before streaming"),
            var url when url.EndsWith("/throws", StringComparison.Ordinal) => Throws(url, cancellationToken),
            var url when url.EndsWith("/waits", StringComparison.Ordinal) => Waits(url, cancellationToken),
            var url when url.EndsWith("/early", StringComparison.Ordinal) => Early(url, cancellationToken),
            var url when url.EndsWith("/null", StringComparison.Ordinal) => null!,
            var url when url.EndsWith("/null-event", StringComparison.Ordinal) => NullEvent(cancellationToken),
            var url when url.EndsWith("/two-interfaces", StringComparison.Ordinal) => new TwoInterfaces(),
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

    private static async IAsyncEnumerable<FixtureEvent?> NullEvent(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        yield return null;
    }

    private static async IAsyncEnumerable<FixtureEvent> Early(
        string pageUrl,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            yield return new FixtureEvent("chips");
            await Task.Yield();
            yield return new FixtureEvent("playlist");
        }
        finally
        {
            Disposed(pageUrl);
        }
    }

    private sealed class TwoInterfaces : IAsyncEnumerable<FixtureEvent>, IAsyncEnumerable<string>
    {
        IAsyncEnumerator<FixtureEvent> IAsyncEnumerable<FixtureEvent>.GetAsyncEnumerator(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        IAsyncEnumerator<string> IAsyncEnumerable<string>.GetAsyncEnumerator(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static async IAsyncEnumerable<FixtureEvent> Throws(
        string pageUrl,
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
            Disposed(pageUrl);
        }
    }

    private static async IAsyncEnumerable<FixtureEvent> Waits(
        string pageUrl,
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
            Disposed(pageUrl);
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
