# VardyParty.LocalService.Client

Client library for discovering and calling a VardyParty Local Service on the LAN.

## Play resolution (V1/FB)

```csharp
var client = new LocalServicePlayClient(httpClient);
var result = await client.ResolveAsync(new PlayRequest
{
    PageUrl = "https://player.example/match.html",
    ResolutionStrategy = "v1",
    StreamName = "stream-label-1" // optional → ?stream=stream-label-1
});
```

When `StreamName` is omitted on a multi-stream page, the local service selects the first listed stream.

## V2 resolution (`POST /v2`)

V1/FB pages stay on `GET /play/{url}`. A catalog `resolutionStrategy` of `v2`, or a `source` of `mp` when strategy is omitted, calls `POST /v2`. The host answers with NDJSON (`application/x-ndjson`): one JSON object per line. `ResolveAsync` reads that stream and copies the playlist, `RequestHeaders`, `RewrittenSegments`, and `Streams` onto `PlayResult`.

```csharp
var client = new LocalServicePlayClient(httpClient);
if (await client.SupportsV2ChromeAsync())
{
    var result = await client.ResolveAsync(new PlayRequest
    {
        PageUrl = "https://www.example.test/football/match.html",
        ResolutionStrategy = "v2",
        StreamName = "Chip A"
    });
    // result.Url = playlist the client can GET
    // result.RequestHeaders = iframe Referer / Origin / User-Agent
    // result.RewrittenSegments = video/mp2t URLs (do not probe playlist-relative .json)
    // result.Streams = chip labels from the NDJSON chips event
}
```

`SupportsV2ChromeAsync` is true when health advertises `v2.chrome` or the legacy name `mp.chrome`. `v2` and the legacy names `mp` and `madplay` still count as the v2 route capability.

Bring-up on a desktop: [docs/V2_CHROME.md](docs/V2_CHROME.md). Contract: [docs/V2_PROTOCOL.md](docs/V2_PROTOCOL.md).
