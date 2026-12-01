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
                typeof(IAsyncEnumerable<object>),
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

    public static IAsyncEnumerable<object> Stream(
        IServiceProvider services,
        string pageUrl,
        CancellationToken cancellationToken)
    {
        StreamPages.Add(pageUrl);
        return new OneShot("playlist");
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
