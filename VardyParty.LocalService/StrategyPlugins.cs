using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.Loader;
using VardyParty.LocalService.Compute;

namespace VardyParty.LocalService;

/// <summary>
/// Strategy assemblies are plugins. They are not package references of the host.
/// The private release copies the published plugin DLLs next to the host, and
/// this loader calls their registration methods when those files are present.
/// </summary>
internal static class StrategyPlugins
{
    private const string EntryTypeName = "VardyParty.LocalService.Plugins.LocalServicePluginEntry";

    private static readonly Type[] BeginParameterTypes =
    [
        typeof(IServiceProvider),
        typeof(string),
        typeof(string),
        typeof(TimeSpan?),
        typeof(TimeSpan?),
        typeof(TimeSpan?),
        typeof(TimeSpan?),
        typeof(TimeSpan?)
    ];

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var directory = AppContext.BaseDirectory;
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "VardyParty.LocalService.*.dll").OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            var assemblyName = Path.GetFileNameWithoutExtension(path);
            if (assemblyName is "VardyParty.LocalService" or "VardyParty.LocalService.Client")
            {
                continue;
            }

            Load(path);
        }

        foreach (var entry in Entries())
        {
            entry.GetMethod("Register")?.Invoke(null, [services, configuration]);
        }
    }

    public static object? Find(IServiceProvider services, string operation)
    {
        foreach (var entry in Entries())
        {
            var declared = entry.GetField("Operation")?.GetValue(null) as string;
            if (!string.Equals(declared, operation, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return entry.GetMethod("GetPlugin")?.Invoke(null, [services]);
        }

        return null;
    }

    public static IDisposable Begin(IServiceProvider services, string operation, string? dnsOverHttps, string? proxy)
    {
        foreach (var entry in Entries())
        {
            var declared = entry.GetField("Operation")?.GetValue(null) as string;
            if (!string.Equals(declared, operation, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var begin = entry.GetMethod("Begin", BeginParameterTypes);
            if (begin is null)
            {
                if (entry.GetMethod("Begin") is not null)
                {
                    throw new InvalidOperationException(
                        $"Plugin {operation} Begin must be Begin(IServiceProvider, string, string, TimeSpan?, TimeSpan?, TimeSpan?, TimeSpan?, TimeSpan?).");
                }

                return EmptyBegin.Instance;
            }

            var args = new object?[]
            {
                services,
                dnsOverHttps,
                proxy,
                proxy is null ? null : PhonePathBudget.ChipWait,
                proxy is null ? null : PhonePathBudget.PlaylistWait,
                proxy is null ? null : PhonePathBudget.SegmentWait,
                proxy is null ? null : PhonePathBudget.WarmPlaylistWait,
                proxy is null ? null : PhonePathBudget.WarmSegmentWait
            };
            return begin.Invoke(null, args) as IDisposable ?? EmptyBegin.Instance;
        }

        return EmptyBegin.Instance;
    }

    private static IEnumerable<Type> Entries() =>
        AppDomain.CurrentDomain.GetAssemblies()
            .Select(assembly => assembly.GetType(EntryTypeName))
            .Where(type => type is not null)!;

    private sealed class EmptyBegin : IDisposable
    {
        public static readonly EmptyBegin Instance = new();
        public void Dispose() { }
    }

    public static string StrategyId(string operation) =>
        Entry(operation)?.GetField("StrategyId")?.GetValue(null) as string ?? operation;

    public static Task<object> ResolveAsync(IServiceProvider services, string operation, params object?[] args) =>
        InvokeReturnedTask(EntryMethod(operation, "ResolveAsync"), WithServices(services, args));

    public static IAsyncEnumerable<object> StreamAsync(
        IServiceProvider services,
        string operation,
        params object?[] args)
    {
        var enumerable = Call(EntryMethod(operation, "StreamAsync"), WithServices(services, args))
            ?? throw new InvalidOperationException($"Plugin {operation} StreamAsync returned null.");
        var cancellationToken = args.OfType<CancellationToken>().LastOrDefault();
        return Enumerate(enumerable, cancellationToken, operation);
    }

    public static async Task ApplyDnsAsync(IServiceProvider services, string? template)
    {
        foreach (var entry in Entries())
        {
            var method = entry.GetMethod("ApplyDnsAsync");
            if (method is null)
            {
                continue;
            }

            await InvokePending(method.Invoke(null, [services, template]));
        }
    }

    public static async Task DisposeAsync(IServiceProvider services)
    {
        foreach (var entry in Entries())
        {
            var method = entry.GetMethod("DisposeAsync");
            if (method is null)
            {
                continue;
            }

            await InvokePending(method.Invoke(null, [services]));
        }
    }

    private static Type? Entry(string operation) =>
        Entries().FirstOrDefault(entry =>
            string.Equals(entry.GetField("Operation")?.GetValue(null) as string, operation, StringComparison.OrdinalIgnoreCase));

    private static MethodInfo EntryMethod(string operation, string methodName)
    {
        var entry = Entry(operation) ?? throw new InvalidOperationException($"{operation} plugin not registered");
        return entry.GetMethod(methodName) ?? throw new MissingMethodException(entry.FullName, methodName);
    }

    private static object?[] WithServices(IServiceProvider services, object?[] args)
    {
        var invoke = new object?[args.Length + 1];
        invoke[0] = services;
        Array.Copy(args, 0, invoke, 1, args.Length);
        return invoke;
    }

    /// <summary>
    /// <see cref="MethodBase.Invoke(object?, object?[]?)"/> wraps whatever the plugin throws in a
    /// <see cref="TargetInvocationException"/>; rethrow the real exception so logs show it.
    /// </summary>
    private static object? Call(MethodInfo method, object?[] args)
    {
        try
        {
            return method.Invoke(null, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private static async Task<object> InvokeReturnedTask(MethodInfo method, object?[] args)
    {
        var task = Call(method, args) as Task
            ?? throw new InvalidOperationException(
                $"Plugin method {method.DeclaringType?.FullName}.{method.Name} did not return a Task.");
        await task.ConfigureAwait(false);
        var result = task.GetType().GetProperty("Result")
            ?? throw new InvalidOperationException(
                $"Plugin method {method.DeclaringType?.FullName}.{method.Name} returned {task.GetType().FullName}, which has no Result.");
        return result.GetValue(task)
            ?? throw new InvalidOperationException(
                $"Plugin method {method.DeclaringType?.FullName}.{method.Name} returned a null result.");
    }

    private static async Task InvokePending(object? pending)
    {
        switch (pending)
        {
            case Task task:
                await task;
                break;
            case ValueTask valueTask:
                await valueTask;
                break;
        }
    }

    private static readonly MethodInfo BoxMethod =
        typeof(StrategyPlugins).GetMethod(nameof(Box), BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("StrategyPlugins.Box is missing.");

    /// <summary>
    /// Adapts what a plugin returned to <see cref="IAsyncEnumerable{T}"/> of object through the interface,
    /// never by member name: a compiler-generated <c>async IAsyncEnumerable&lt;T&gt;</c> iterator implements
    /// <c>GetAsyncEnumerator</c>, <c>MoveNextAsync</c> and <c>Current</c> as private explicit members that
    /// by-name reflection cannot see.
    /// </summary>
    private static IAsyncEnumerable<object> Enumerate(
        object enumerable,
        CancellationToken cancellationToken,
        string operation)
    {
        if (enumerable is IAsyncEnumerable<object> boxed)
        {
            // Covariance covers every reference-type element.
            return Box(boxed, cancellationToken);
        }

        var type = enumerable.GetType();
        var contract = type.GetInterfaces().FirstOrDefault(candidate =>
            candidate.IsGenericType && candidate.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
            ?? throw new InvalidOperationException(
                $"Plugin {operation} StreamAsync returned {type.FullName}, which does not implement IAsyncEnumerable<T>.");
        return (IAsyncEnumerable<object>)(BoxMethod.MakeGenericMethod(contract.GetGenericArguments()[0])
            .Invoke(null, [enumerable, cancellationToken])
            ?? throw new InvalidOperationException(
                $"Plugin {operation} StreamAsync returned {type.FullName}, which could not be adapted to IAsyncEnumerable<object>."));
    }

    private static async IAsyncEnumerable<object> Box<T>(
        IAsyncEnumerable<T> source,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in source.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item
                ?? throw new InvalidOperationException(
                    $"Plugin stream {typeof(T).FullName} yielded a null event.");
        }
    }

    public static int StatusCodeOf(object value) => (int)(Get(value, "StatusCode") ?? 500);

    public static string? Text(object value, string name) => Get(value, name) as string;

    public static long? TimingsTotal(object value)
    {
        var timings = Get(value, "Timings");
        return timings is null ? null : Get(timings, "Total") as long?;
    }

    public static string EventType(object value) => Get(value, "Type") as string ?? "";

    public static int? EventStatus(object value) => Get(value, "StatusCode") as int?;

    private static Assembly? FindLoaded(string assemblyName) =>
        AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => assembly.GetName().Name == assemblyName);

    private static void Load(string pathOrName)
    {
        var path = Path.IsPathRooted(pathOrName)
            ? pathOrName
            : Path.Combine(AppContext.BaseDirectory, pathOrName);
        if (!File.Exists(path))
        {
            return;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        if (FindLoaded(name) is not null)
        {
            return;
        }

        AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
    }

    private static object? Get(object target, string name) =>
        target.GetType().GetProperty(name)?.GetValue(target);

}

internal sealed class HostV2Request
{
    public string? PageUrl { get; set; }
    public string? Stream { get; set; }
    public bool ListOnly { get; set; }
    public bool StreamResults { get; set; }
}
