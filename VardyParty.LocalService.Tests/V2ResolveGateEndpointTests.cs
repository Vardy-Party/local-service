using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService.Tests;

public sealed class V2ResolveGateEndpointTests
{
    [Fact]
    public async Task PostV2_WhenCancelledWhileQueued_DoesNotReleaseTheGate()
    {
        // Arrange
        V2ResolveGateSink.EnsureLoaded();
        var logs = new ConcurrentQueue<string>();
        var requestLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failureLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var factory = new V2ResolveGateFactory((message, exception) =>
        {
            if (exception is not null)
            {
                logs.Enqueue(exception.ToString());
            }

            logs.Enqueue(message);
            if (message.Contains("/v2 request from", StringComparison.Ordinal))
            {
                requestLogged.TrySetResult();
            }

            if (message.Contains("/v2 failed for", StringComparison.Ordinal))
            {
                failureLogged.TrySetResult();
            }
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Vardy-Vpn", "0");
        var held = await V2ChromeWaitGate.EnterResolveAsync(CancellationToken.None);
        try
        {
            using var cts = new CancellationTokenSource();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/v2")
            {
                Content = JsonContent.Create(new { pageUrl = "https://example.test/match" })
            };

            // Act
            var sendTask = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await requestLogged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            try
            {
                using var response = await sendTask;
            }
            catch (OperationCanceledException)
            {
            }

            await failureLogged.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(200);

            // Assert
            Assert.Equal(0, V2ChromeWaitGate.OneResolve.CurrentCount);
            Assert.DoesNotContain(logs, line => line.Contains("SemaphoreFullException", StringComparison.Ordinal));
        }
        finally
        {
            held.Dispose();
        }

        Assert.Equal(1, V2ChromeWaitGate.OneResolve.CurrentCount);
    }

    private sealed class V2ResolveGateFactory : WebApplicationFactory<Program>
    {
        private readonly Action<string, Exception?> _onLog;

        public V2ResolveGateFactory(Action<string, Exception?> onLog)
        {
            _onLog = onLog;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSolutionRelativeContentRoot("VardyParty.LocalService");
            builder.UseSetting("Testing:BypassAuth", "true");
            builder.UseSetting("Auth0:Domain", "idp.example.invalid");
            builder.UseSetting("Auth0:Audience", "https://api.example.test");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(new V2ResolveGateMarker());
                services.AddSingleton<ILoggerProvider>(new CaptureLoggerProvider(_onLog));
            });
        }
    }

    private sealed class CaptureLoggerProvider(Action<string, Exception?> onLog) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(onLog);

        public void Dispose()
        {
        }

        private sealed class CaptureLogger(Action<string, Exception?> onLog) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                onLog(formatter(state, exception), exception);
            }
        }

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}

public sealed class V2ResolveGateMarker;

public static class V2ResolveGateSink
{
    public static void EnsureLoaded()
    {
        const string assemblyName = "VardyParty.LocalService.FixturePlugin.v2";
        if (AppDomain.CurrentDomain.GetAssemblies().Any(assembly => assembly.GetName().Name == assemblyName))
        {
            return;
        }

        var path = Path.Combine(Path.GetTempPath(), assemblyName + ".dll");
        Emit(path, assemblyName);
        AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    public static object? GetPlugin(IServiceProvider services) =>
        services.GetService(typeof(V2ResolveGateMarker)) is null ? null : new object();

    public static object Stream(
        IServiceProvider services,
        string pageUrl,
        string? stream,
        bool listOnly,
        bool streamResults,
        CancellationToken cancellationToken) => OneShot();

    private static async IAsyncEnumerable<object> OneShot()
    {
        await Task.Yield();
        yield return new { Type = "chips" };
    }

    private static void Emit(string path, string assemblyName)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        var module = assembly.DefineDynamicModule("main");
        var type = module.DefineType(
            "VardyParty.LocalService.Plugins.LocalServicePluginEntry",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);

        var operationField = type.DefineField("Operation", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal);
        operationField.SetConstant("v2");
        var strategyField = type.DefineField("StrategyId", typeof(string), FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal);
        strategyField.SetConstant("v2");

        var getPlugin = type.DefineMethod(
            "GetPlugin",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(object),
            [typeof(IServiceProvider)]);
        var getPluginIl = getPlugin.GetILGenerator();
        getPluginIl.Emit(OpCodes.Ldarg_0);
        getPluginIl.Emit(OpCodes.Call, typeof(V2ResolveGateSink).GetMethod(nameof(GetPlugin))!);
        getPluginIl.Emit(OpCodes.Ret);

        var stream = type.DefineMethod(
            "StreamAsync",
            MethodAttributes.Public | MethodAttributes.Static,
            typeof(object),
            [typeof(IServiceProvider), typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(CancellationToken)]);
        var streamIl = stream.GetILGenerator();
        for (var i = 0; i < 6; i++)
        {
            streamIl.Emit(OpCodes.Ldarg, i);
        }

        streamIl.Emit(OpCodes.Call, typeof(V2ResolveGateSink).GetMethod(nameof(Stream))!);
        streamIl.Emit(OpCodes.Ret);

        type.CreateType();
        using var file = File.Create(path);
        assembly.Save(file);
    }
}
