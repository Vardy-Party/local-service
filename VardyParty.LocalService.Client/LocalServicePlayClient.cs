using System.Text;
using System.Text.Json;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.LocalService.Client.Models;

namespace VardyParty.LocalService.Client;

public sealed class LocalServicePlayClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly HttpClient _httpClient;
    private readonly LocalServiceDiscoveryClient _discoveryClient;
    private readonly LocalServiceClientOptions _options;
    private string? _cachedBaseUrl;
    private DateTimeOffset _cachedBaseUrlAt = DateTimeOffset.MinValue;
    private string[] _cachedCapabilities = [];
    private DateTimeOffset _capabilitiesCachedAt = DateTimeOffset.MinValue;

    public LocalServicePlayClient(HttpClient httpClient, LocalServiceClientOptions? options = null)
    {
        _httpClient = httpClient;
        _options = options ?? new LocalServiceClientOptions();
        _discoveryClient = new LocalServiceDiscoveryClient(_options);
    }

    public string? DiscoveredServiceVersion { get; private set; }

    public async Task<bool> SupportsPlayStreamQueryAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        return DiscoveryCapabilities.SupportsPlayStreamQuery(_cachedCapabilities);
    }

    public async Task<string?> GetDiscoveredServiceVersionAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(DiscoveredServiceVersion))
            return DiscoveredServiceVersion;

        _capabilitiesCachedAt = DateTimeOffset.MinValue;
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        return DiscoveredServiceVersion;
    }

    public async Task<bool> IsHealthyAsync(CancellationToken cancellationToken = default)
    {
        var baseUrl = await ResolveBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return false;
        }

        if (await CheckHealthAsync(baseUrl, cancellationToken))
        {
            return true;
        }

        InvalidateDiscoveryCache();
        baseUrl = await ResolveBaseUrlAsync(cancellationToken);
        return !string.IsNullOrWhiteSpace(baseUrl) && await CheckHealthAsync(baseUrl, cancellationToken);
    }

    public async Task<PlayResult?> ResolveAsync(PlayRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.PageUrl))
        {
            return null;
        }

        var baseUrl = await ResolveBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        await RefreshCapabilitiesIfNeededAsync(cancellationToken);

        if (UsesV2(request))
        {
            return await ResolveOnEndpointAsync(
                baseUrl,
                (url, token) => CallV2EndpointAsync(url, request, token),
                cancellationToken);
        }

        var effectiveRequest = DiscoveryCapabilities.SupportsPlayStreamQuery(_cachedCapabilities)
            ? request
            : new PlayRequest { PageUrl = request.PageUrl };

        return await ResolveOnEndpointAsync(
            baseUrl,
            (url, token) => CallPlayEndpointAsync(url, effectiveRequest, token),
            cancellationToken);
    }

    /// <summary>
    /// Catalog <c>v2</c> (and legacy source <c>mp</c> when strategy is omitted) uses <c>POST /v2</c>.
    /// An explicit <c>v1</c> or <c>fb</c> strategy stays on <c>GET /play</c>.
    /// </summary>
    internal static bool UsesV2(PlayRequest request)
    {
        var strategy = request.ResolutionStrategy?.Trim();
        if (IsV2Name(strategy))
        {
            return true;
        }

        if (IsV1Name(strategy))
        {
            return false;
        }

        return IsV2Name(request.Source);
    }

    private static bool IsV2Name(string? value) =>
        string.Equals(value, "v2", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "mp", StringComparison.OrdinalIgnoreCase);

    private static bool IsV1Name(string? value) =>
        string.Equals(value, "v1", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "fb", StringComparison.OrdinalIgnoreCase);

    private async Task<PlayResult?> ResolveOnEndpointAsync(
        string baseUrl,
        Func<string, CancellationToken, Task<PlayResult?>> call,
        CancellationToken cancellationToken)
    {
        var result = await call(baseUrl, cancellationToken);
        if (result != null)
        {
            return result;
        }

        InvalidateDiscoveryCache();
        var refreshed = await ResolveBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(refreshed))
        {
            return null;
        }

        return await call(refreshed, cancellationToken);
    }

    public async Task<bool> SupportsV2ChromeAsync(CancellationToken cancellationToken = default)
    {
        await RefreshCapabilitiesIfNeededAsync(cancellationToken);
        return DiscoveryCapabilities.SupportsV2Chrome(_cachedCapabilities);
    }

    private async Task<bool> CheckHealthAsync(string baseUrl, CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            var response = await _httpClient.GetAsync($"{baseUrl.TrimEnd('/')}/health", cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            ApplyHealthPayload(doc.RootElement);
            _capabilitiesCachedAt = DateTimeOffset.UtcNow;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task RefreshCapabilitiesIfNeededAsync(CancellationToken cancellationToken)
    {
        if (_capabilitiesCachedAt != DateTimeOffset.MinValue
            && DateTimeOffset.UtcNow - _capabilitiesCachedAt < TimeSpan.FromSeconds(_options.DiscoveryCacheSeconds)
            && _cachedCapabilities.Length > 0)
        {
            return;
        }

        var baseUrl = await ResolveBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            _cachedCapabilities = [];
            DiscoveredServiceVersion = null;
            _capabilitiesCachedAt = DateTimeOffset.UtcNow;
            return;
        }

        await CheckHealthAsync(baseUrl, cancellationToken);
    }

    private void ApplyHealthPayload(JsonElement root)
    {
        _cachedCapabilities = ParseCapabilities(root);
        var version = ParseServiceVersion(root);
        if (!string.IsNullOrWhiteSpace(version))
            DiscoveredServiceVersion = version;
    }

    private static string[] ParseCapabilities(JsonElement root)
    {
        if (!root.TryGetProperty("capabilities", out var capabilitiesElement)
            || capabilitiesElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return capabilitiesElement.EnumerateArray()
            .Select(element => element.GetString())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToArray();
    }

    private static string? ParseServiceVersion(JsonElement root)
    {
        if (root.TryGetProperty("serviceVersion", out var serviceVersionEl)
            && serviceVersionEl.ValueKind == JsonValueKind.String)
        {
            var serviceVersion = serviceVersionEl.GetString();
            if (!string.IsNullOrWhiteSpace(serviceVersion))
                return serviceVersion.Trim();
        }

        if (root.TryGetProperty("version", out var versionEl)
            && versionEl.ValueKind == JsonValueKind.String)
        {
            var version = versionEl.GetString();
            if (!string.IsNullOrWhiteSpace(version))
                return version.Trim();
        }

        return null;
    }

    private async Task<PlayResult?> CallPlayEndpointAsync(
        string baseUrl,
        PlayRequest request,
        CancellationToken cancellationToken)
    {
        var playPath = $"{baseUrl.TrimEnd('/')}/play/{Uri.EscapeDataString(request.PageUrl)}";
        if (!string.IsNullOrWhiteSpace(request.StreamName))
        {
            playPath += $"?stream={Uri.EscapeDataString(request.StreamName.Trim())}";
        }

        try
        {
            using var response = await _httpClient.GetAsync(playPath, cancellationToken);
            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var errorResult = JsonSerializer.Deserialize<PlayResult>(json, JsonOptions);
                return new PlayResult
                {
                    Error = errorResult?.Error ?? $"Local service returned HTTP {(int)response.StatusCode}",
                    Timings = errorResult?.Timings
                };
            }

            return JsonSerializer.Deserialize<PlayResult>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private async Task<PlayResult?> CallV2EndpointAsync(
        string baseUrl,
        PlayRequest request,
        CancellationToken cancellationToken)
    {
        var path = $"{baseUrl.TrimEnd('/')}/v2";
        var payload = JsonSerializer.Serialize(new
        {
            pageUrl = request.PageUrl,
            stream = string.IsNullOrWhiteSpace(request.StreamName) ? null : request.StreamName.Trim(),
            streamResults = true
        });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var message = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };
        message.Headers.TryAddWithoutValidation("X-Vardy-Mp-Stream", "1");
        message.Headers.Accept.ParseAdd("application/x-ndjson");

        try
        {
            using var response = await _httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var reader = new StreamReader(body);
            PlayResult? playlist = null;
            List<string>? streams = null;
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var parsed = ParseV2Line(status, line);
                if (parsed.Result.Streams is { Count: > 0 })
                {
                    streams = parsed.Result.Streams;
                }

                if (parsed.IsErrorEvent)
                {
                    parsed.Result.Streams ??= streams;
                    return parsed.Result;
                }

                if (!string.IsNullOrWhiteSpace(parsed.Result.Url))
                {
                    parsed.Result.Streams ??= streams;
                    playlist = parsed.Result;
                }
                else if (!response.IsSuccessStatusCode && !string.IsNullOrWhiteSpace(parsed.Result.Error) && playlist is null)
                {
                    parsed.Result.Streams ??= streams;
                    playlist = parsed.Result;
                }
            }

            if (playlist is not null)
            {
                playlist.Streams ??= streams;
                return playlist;
            }

            return new PlayResult
            {
                Error = response.IsSuccessStatusCode
                    ? "no playlist event"
                    : $"Local service returned HTTP {status}",
                Streams = streams
            };
        }
        catch
        {
            return null;
        }
    }

    private static V2Line ParseV2Line(int status, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? typeElement.GetString()
                : null;
            var headers = ReadStringMap(root, "requestHeaders");
            var rewritten = ReadStringList(root, "rewrittenSegments");
            var streams = ReadStringList(root, "streams");
            PlayTimings? timings = null;
            if (root.TryGetProperty("timings", out var timingsElement) && timingsElement.ValueKind == JsonValueKind.Object)
            {
                timings = new PlayTimings
                {
                    Start = timingsElement.TryGetProperty("start", out var start) && start.TryGetInt64(out var startValue) ? startValue : 0,
                    Total = timingsElement.TryGetProperty("total", out var total) && total.TryGetInt64(out var totalValue) ? totalValue : 0
                };
            }

            var error = root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.String
                ? errorElement.GetString()
                : null;
            var isError = string.Equals(type, "error", StringComparison.OrdinalIgnoreCase);
            if (isError && string.IsNullOrWhiteSpace(error))
            {
                error = $"Local service returned HTTP {status}";
            }

            return new V2Line(
                isError,
                new PlayResult
                {
                    Url = root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String ? url.GetString() : null,
                    Error = error,
                    RequestHeaders = headers,
                    RewrittenSegments = rewritten,
                    Streams = streams,
                    Timings = timings
                });
        }
        catch (JsonException)
        {
            return new V2Line(false, new PlayResult { Error = $"Local service returned HTTP {status}" });
        }
    }

    private static Dictionary<string, string>? ReadStringMap(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                map[property.Name] = property.Value.GetString() ?? "";
            }
        }

        return map.Count == 0 ? null : map;
    }

    private static List<string>? ReadStringList(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var values = element.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToList();
        return values.Count == 0 ? null : values;
    }

    private readonly struct V2Line
    {
        public V2Line(bool isErrorEvent, PlayResult result)
        {
            IsErrorEvent = isErrorEvent;
            Result = result;
        }

        public bool IsErrorEvent { get; }
        public PlayResult Result { get; }
    }

    private async Task<string?> ResolveBaseUrlAsync(CancellationToken cancellationToken)
    {
        var cacheTtl = TimeSpan.FromSeconds(_options.DiscoveryCacheSeconds);
        if (!string.IsNullOrWhiteSpace(_cachedBaseUrl) && DateTimeOffset.UtcNow - _cachedBaseUrlAt < cacheTtl)
        {
            return _cachedBaseUrl;
        }

        var discovered = await _discoveryClient.DiscoverBaseUrlAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(discovered))
        {
            return null;
        }

        _cachedBaseUrl = discovered.TrimEnd('/');
        _cachedBaseUrlAt = DateTimeOffset.UtcNow;
        return _cachedBaseUrl;
    }

    private void InvalidateDiscoveryCache()
    {
        _cachedBaseUrl = null;
        _cachedBaseUrlAt = DateTimeOffset.MinValue;
        _cachedCapabilities = [];
        DiscoveredServiceVersion = null;
        _capabilitiesCachedAt = DateTimeOffset.MinValue;
    }
}
