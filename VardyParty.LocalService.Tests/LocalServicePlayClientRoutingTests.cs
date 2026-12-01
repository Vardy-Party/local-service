using System.Net;
using System.Text;
using System.Text.Json;
using VardyParty.LocalService.Client;
using VardyParty.LocalService.Client.Discovery;
using VardyParty.LocalService.Client.Models;

namespace VardyParty.LocalService.Tests;

public sealed class LocalServicePlayClientRoutingTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public async Task ResolveAsync_WhenV1_UsesPlayEndpoint()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/health")
            {
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
                {
                    status = "ok",
                    capabilities = new[] { DiscoveryCapabilities.PlayStreamQuery, DiscoveryCapabilities.Mp }
                }, JsonOptions)));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.StartsWith("/play/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(JsonSerializer.Serialize(new
                {
                    url = "https://cdn.example/v1.m3u8"
                }, JsonOptions)));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = new LocalServicePlayClient(new HttpClient(handler), new LocalServiceClientOptions
        {
            UseDiscovery = false,
            BaseUrl = "http://127.0.0.1:9"
        });

        var result = await client.ResolveAsync(new PlayRequest
        {
            PageUrl = "https://example.test/fb",
            ResolutionStrategy = "v1",
            StreamName = "s1"
        });

        Assert.NotNull(result);
        Assert.Equal("https://cdn.example/v1.m3u8", result!.Url);
        Assert.Null(result.RewrittenSegments);
        Assert.Contains(handler.Paths, p => p.StartsWith("/play/", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Paths, p => p == "/v2");
    }

    [Fact]
    public async Task ResolveAsync_WhenV2_PostsNdjsonToV2()
    {
        string? body = null;
        string? accept = null;
        string? streamHeader = null;
        var handler = new StubHandler(async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/health")
            {
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    status = "ok",
                    capabilities = new[] { DiscoveryCapabilities.V2Chrome, "mp.chrome", "mp" }
                }, JsonOptions));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2")
            {
                body = await request.Content!.ReadAsStringAsync();
                accept = request.Headers.Accept.ToString();
                streamHeader = request.Headers.TryGetValues("X-Vardy-Mp-Stream", out var values)
                    ? values.Single()
                    : null;
                var ndjson = string.Join('\n',
                [
                    """{"type":"chips","streams":["Chip A","Chip B"],"selectedStream":"Chip A"}""",
                    """{"type":"chip","label":"Chip A","url":"https://cdn.example/a.m3u8","requestHeaders":{"referer":"https://player.example/"},"rewrittenSegments":["https://edge.example/seg"]}""",
                    """{"type":"done"}"""
                ]);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new LocalServicePlayClient(new HttpClient(handler), new LocalServiceClientOptions
        {
            UseDiscovery = false,
            BaseUrl = "http://127.0.0.1:9"
        });

        var result = await client.ResolveAsync(new PlayRequest
        {
            PageUrl = "https://example.test/match",
            ResolutionStrategy = "v2",
            StreamName = "Chip A"
        });

        Assert.NotNull(result);
        Assert.Equal("https://cdn.example/a.m3u8", result!.Url);
        Assert.Equal(["Chip A", "Chip B"], result.Streams);
        Assert.Equal(["https://edge.example/seg"], result.RewrittenSegments);
        Assert.Equal("https://player.example/", result.RequestHeaders!["referer"]);
        Assert.Contains("/v2", handler.Paths);
        Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/play/", StringComparison.Ordinal));
        Assert.Contains("https://example.test/match", body);
        Assert.Contains("Chip A", body);
        Assert.Contains("ndjson", accept, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1", streamHeader);
        Assert.True(DiscoveryCapabilities.SupportsV2Chrome(["mp.chrome"]));
        Assert.True(DiscoveryCapabilities.SupportsMp(["mp"]));
    }

    [Fact]
    public async Task ResolveAsync_WhenSourceIsMpAndStrategyOmitted_PostsToV2()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/health")
            {
                return Task.FromResult(JsonResponse("""{"status":"ok","capabilities":["v2.chrome"]}"""));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath == "/v2")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"type":"chip","url":"https://cdn.example/from-source.m3u8"}""", Encoding.UTF8, "application/x-ndjson")
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = new LocalServicePlayClient(new HttpClient(handler), new LocalServiceClientOptions
        {
            UseDiscovery = false,
            BaseUrl = "http://127.0.0.1:9"
        });

        var result = await client.ResolveAsync(new PlayRequest
        {
            PageUrl = "https://example.test/match",
            Source = "mp"
        });

        Assert.Equal("https://cdn.example/from-source.m3u8", result!.Url);
        Assert.Contains("/v2", handler.Paths);
        Assert.DoesNotContain(handler.Paths, p => p.StartsWith("/play/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResolveAsync_WhenStrategyIsV1_IgnoresMpSource()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath == "/health")
            {
                return Task.FromResult(JsonResponse("""{"status":"ok","capabilities":["play.stream","v2"]}"""));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri.AbsolutePath.StartsWith("/play/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse("""{"url":"https://cdn.example/v1.m3u8"}"""));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var client = new LocalServicePlayClient(new HttpClient(handler), new LocalServiceClientOptions
        {
            UseDiscovery = false,
            BaseUrl = "http://127.0.0.1:9"
        });

        var result = await client.ResolveAsync(new PlayRequest
        {
            PageUrl = "https://example.test/fb",
            ResolutionStrategy = "v1",
            Source = "mp"
        });

        Assert.Equal("https://cdn.example/v1.m3u8", result!.Url);
        Assert.DoesNotContain(handler.Paths, p => p == "/v2");
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public List<string> Paths { get; } = [];

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            return await _handler(request, cancellationToken);
        }
    }
}
