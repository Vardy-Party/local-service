# V2 vs V1/FB play protocol

LocalService exposes two play APIs. Mobile, TV, and desktop clients call the desktop machine; only the desktop runs a browser.

Strategy selection is **catalog-driven** (`resolutionStrategy` / `source`): **v1** / **fb** → `GET /play`, **v2** / **mp** → `POST /v2`. Do not route plug-ins by host sniffing.

```mermaid
flowchart LR
  catalog[Catalog fields]
  catalog --> strategy{resolutionStrategy}
  strategy -->|v1 or fb| play["GET /play"]
  strategy -->|v2| post["POST /v2 NDJSON"]
  strategy -->|omitted| source{source}
  source -->|mp| post
  source -->|fb or empty| play
```

## V1 / FB pages — unchanged

```http
GET /play/{url-escaped-page}?stream={optional}
Authorization: Bearer <Auth0 access token>
```

Playwright launches bundled Chromium, clicks a play button, returns:

```json
{
  "url": "https://cdn.example/playlist.m3u8",
  "requestHeaders": { "referer": "...", "user-agent": "..." }
}
```

Capability: `play.stream` (and `v2` for multi-stream chip pages that still use Playwright `/play`). Clients also accept the legacy capability name `mp`.

## V2 match pages

```http
POST /v2
Authorization: Bearer <Auth0 access token>
Content-Type: application/json
Accept: application/x-ndjson
X-Vardy-Mp-Stream: 1
```

```json
{
  "pageUrl": "https://www.example.test/football/match-12345/home-vs-away.html",
  "stream": "Chip A",
  "listOnly": false
}
```

| Field | Required | Notes |
| --- | --- | --- |
| `pageUrl` | yes | Absolute `http(s)` match URL from the API |
| `stream` | no | Chip label (e.g. `Chip A`) or 0-based index. Omitted = autoplay / first chip |
| `listOnly` | no | Return chip names without waiting for `.m3u8` |
| `streamResults` | no | Forwarded to the v2 plugin. The HTTP response after the plugin starts is NDJSON either way. |

Capability advertised on `GET /health`: **`v2.chrome`**. Clients also accept the legacy name `mp.chrome`.

Validation failures before the plugin runs (`pageUrl` missing, v2 disabled, plugin not registered) are one JSON object and an HTTP status. Once the plugin starts, the body is `application/x-ndjson`.

### Playlist fields

These fields are carried on the NDJSON `chip` line (and `streams` on the `chips` line). A single JSON object with the same shape is what older callers stored as `PlayResult`.

```json
{
  "url": "https://cdn.example/hedy/sx_805438/index.m3u8",
  "requestHeaders": {
    "user-agent": "Mozilla/5.0 … Chrome/…",
    "referer": "https://player.example/",
    "origin": "https://player.example"
  },
  "streams": ["Chip A", "Chip B"],
  "selectedStream": "Chip A",
  "playerIframe": "https://player.example/",
  "rewrittenSegments": [
    "https://edge.example/cfall/s2001/v3b/…/seg.exe?_ver=&_s1=&_s2="
  ],
  "clientCapable": {
    "getPlaylist": true,
    "getPlaylistRelativeSegments": false
  },
  "browser": {
    "engine": "system-chrome",
    "cdpAttached": true,
    "wipedToAboutBlank": false,
    "finalUrl": "https://player.example/football/…",
    "chromePath": "/usr/bin/google-chrome-stable"
  },
  "timings": { "start": 0, "total": 12345 }
}
```

The `browser` object above is an example only. `chromePath` and `engine` reflect whichever browser ran; by default that is the Playwright-installed `chromium` under `PLAYWRIGHT_BROWSERS_PATH`, not a system Chrome such as `/usr/bin/google-chrome-stable` (used only for an explicit `CHROME` / `Chrome:ExecutablePath`, or as the last-resort auto-detect).

`url` + `requestHeaders` are enough for existing `M3U8Response` deserializers. Extra fields are for health and later playback.

### Streaming response

`Content-Type: application/x-ndjson`. One JSON object per line, flushed as Chrome captures it. Page 2 stays open; chips after the first use a short warm wait.

```json
{"type":"chips","streams":["Chip A","Chip B"],"selectedStream":"Chip A"}
{"type":"chip","label":"Chip A","url":"https://cdn.example/a.m3u8","requestHeaders":{"referer":"https://player.example/"},"rewrittenSegments":["https://edge.example/seg.exe?_s2="]}
{"type":"chip","label":"Chip B","url":"https://cdn.example/b.m3u8","requestHeaders":{"referer":"https://player.example/"},"rewrittenSegments":["https://edge.example/seg2.exe?_s2="]}
{"type":"done"}
```

| `type` | When |
| --- | --- |
| `chips` | Labels are known. Clients can start overlay totals. |
| `chip` | One playlist (or a failed label with `url` omitted) |
| `done` | Chrome is finished |
| `error` | Failed before harvest (`statusCode` 404 / 409 / 422) |

The compute host forwards each NDJSON line as an `rpc-part` frame, then `rpc-result`.

### Status codes

| Code | Meaning |
| --- | --- |
| 200 | Playlist captured (or `listOnly` with chips) |
| 400 | Missing / invalid `pageUrl` |
| 401 | Missing / invalid Auth0 Bearer token |
| 403 | Authenticated but missing `stream-viewer` / `read:streams` |
| 404 | No chips / named stream / m3u8 |
| 409 | Tab wiped to `about:blank` |
| 422 | No browser found, or the explicit `Chrome:ExecutablePath` / `CHROME` file does not exist |
| 500 | Unexpected exception |
| 503 | VPN is wanted and no live exit can carry the request (see below), or v2 is disabled on this host |
| 504 | `/v2` reached its time limit (see below) |

`GET /play` uses the same Auth0 gate. `GET /health` remains anonymous for discovery.

### Time limit and progress

Every `POST /v2` ends within a limit, counted from the moment the service starts handling it, so the VPN check and the wait behind another request are included.

| Request | Limit | Why |
| --- | --- | --- |
| From a Client on the LAN (with or without VPN) | 300 s | The Client gives up after 330 s; this leaves it time to receive the reason |
| Relayed for a paired phone (`X-Vardy-Pop-Proxy`) | 600 s | The phone path waits longer in Chrome (570 s for eight chips) |

What the callers' own waits mean for these:

- The paired phone gives up on the **first chip** after 420 s, so a relayed request with no chip by then never reads the 600 s reason.
- The relay's 630 s `HttpClient` timeout only bounds the wait for the response headers (it streams the body).
- A VPN request gets the plugin's own Chrome waits, as a direct request does, not the phone-path ones. A page whose chips take longer than that through the exit is given up, so that it does not hold the queue.

At the limit the last line is:

```json
{"type":"error","statusCode":504,"error":"v2 time limit reached before the page was finished","reason":"time-limit","correlationId":"..."}
```

`error` is `v2 time limit reached while waiting for another request to finish` when the request never left the queue, and `v2 time limit reached while checking the VPN exit` when the VPN check used up the limit. The HTTP status is also 504 if nothing had been sent yet. It is not a verdict on the page: chips already sent stay usable, and "no streams" stays a 404. Scrape health gets no failure for a queued request, nor for one that had less than 60 s of resolving before the limit.

A stream that has sent its last line (`done`, `error`, or the `chips` list of a `listOnly` request) has answered. Whatever happens while the plugin is still closing (the limit passes, the cleanup fails, the caller leaves), no other line follows, progress lines included, and the report is the usual one. A cancellation caused by a service stop still ends the request as a failure.

A cancelled resolve, or its cleanup, gets 5 s to close its browser. One that takes longer is answered anyway, and keeps the one-resolve gate until it really ends.

**Progress lines are opt-in.** Send `X-Vardy-V2-Progress: 1` and the stream carries a progress line whenever 10 s pass without any line, while queued or resolving:

```json
{"type":"progress","phase":"queued","elapsedSeconds":10}
```

`phase` is `queued` or `resolving`. A caller that asks must be ready for the HTTP status to be 200 once the first progress line is out: a later failure is only in the `error` line's `statusCode`. Without the header there are no progress lines and the status behaves as before. No progress line is sent during the VPN check.

### VPN: fail closed when the Client wants it

Applies to `POST /v2` and `GET /play`. The Client states what it wants with `X-Vardy-Vpn`: `0` means Use VPN is off on that device; header absent (or any other value) means the Client wants VPN.

- `X-Vardy-Vpn: 0`: served direct, as before.
- Anything else: the request is served through the VPN exit of a live, ready tunnel, or it is refused with `503` and `{"error": "<reason>"}`. It is never served on the host PC's own network, whatever the stored profile state.

| `error` | Meaning |
| --- | --- |
| `no vpn profile on this local-service` | This local-service has never stored a VPN profile (a fresh install, or a source run without `Vpn:DevUserProfile`). |
| `vpn exit is offline` | A profile exists but cannot carry the request: unreadable, not enabled, exit not ready, or this connection's tunnel is not up. |
| `vpn egress not verified` | A live exit failed the egress proof (the `detail` field says why). |

**Egress refusal codes.** A `vpn egress not verified` 503 also carries a stable `reason` (`{"error": "vpn egress not verified", "reason": "<code>", "detail": "<text>"}`). A Client should match the code, not the `detail` wording. `detail` is the human text and is never prefixed with the code.

| `reason` | Meaning |
| --- | --- |
| `egress-unverified` | No usable IP echo came back through the VPN proxy. |
| `egress-baseline-unavailable` | This host's own direct address is unknown (never read, unparsable, or older than the allowed age), so the exit cannot be compared with it. |
| `egress-network-unknown` | The host's own network (ASN) is unknown, or only the provider echo came back, so the same-network comparison could not run. |
| `egress-exit-network-unknown` | No network (ASN) is known for the exit or for the host. |
| `egress-provider-unavailable` | The provider exit assertion was required and did not succeed. |
| `egress-same-address` | The exit's public address is this host's own address. |
| `egress-same-network` | The exit is in this host's own country and network. |
| `egress-not-a-provider-exit` | The provider says the address is not one of its VPN exits. |

**Check sites.** The echo is read from `ifconfig.co`, and from `ipinfo.io` when the first gives no usable answer (Vardy-Party/Client#589). Each is asked, then after a pause of half a second both are asked again; the provider exit check, which has no substitute, is tried up to three times. The generic and provider lookups run side by side, and one check takes no longer than 20 s, all tries included. An answer that shows an address ends the tries. The first round of tries shares most of that time (8 s for each generic site, 16 s for the provider check) and the retries what is left, and every comparison above is the same whichever answered. A site that answers has the last word: the next one is never asked to replace a refused address. Both are reached the same way (through the VPN for the exit, direct for this host's own address), so a tunnel that drops between them never sends a check direct. Play is refused as `egress-unverified` when neither answers through the VPN. The second site sees this host's own address when the first does not answer direct. It has no IPv6 address, so a forced-IPv6 read does not ask it, and a "no address in this family" answer is not believed while the host's address came from it. So when the host's address came from it and the host's address in the exit's family is unknown, play is refused as `egress-baseline-unavailable`. An address already known in the other family is kept over a read that gets nothing, for as long as a host address may be reused. The two sites use their own location data, so when the host's address and the exit's came from different sites, the same network alone is refused as `egress-same-network`, whatever the countries. `Vpn:SelfTestProbeUrl` replaces the built-in sites; `Vpn:SelfTestFallbackProbeUrl` adds a fallback to it.

**Proofs and verdicts.** A pass is kept for 5 minutes, for one exit: the profile's server key and endpoint, the claim on it, the exit owner's tunnel socket and the asking connection's. A change to any of them needs a new pass. A check is `verified`, `refused` (`egress-same-address`, `egress-same-network`, `egress-not-a-provider-exit`) or `not-checked` (every other code); only `verified` and `held` allow play. A refusal drops every proof. The self-test always checks and records the result as `/play` does.

**Held pass** (local-service #118). When a check ends `egress-unverified` or `egress-provider-unavailable`, a pass for this same exit that is no older than 15 minutes is held: play is allowed on it, the log says so and the verdict is `held`. An address that was seen must be the proven one. Nothing is held after a refusal, for another code, or once any part of the exit changed (including not ready and ready again), and a held pass does not renew its age. A different address seen through the exit by any connection drops every pass of the old one. A pass's age must be inside the limit on both the wall clock and the monotonic clock. A read of the host's own address that takes more than 3 s goes on while the exit is asked; both end with the check. Its tries take at most 11 s, which leaves the read of the other IP family its 8 s. Inside a proof's 5 minutes, a self-test whose own check got no usable answer also reports `held`. A held self-test answers `ok: true` with `held: {"ageSeconds": n}` (otherwise `held` is null). `GET /vpn`'s `egress` block adds `verdict` and `provenAtUtc` (when the current exit last passed, or null); the block is null when the latest check was a pass for an exit that is no longer current.

`POST /vpn/self-test` reports the same verdict on its `egress.probe` hop: every hop is `{"id", "ok", "detail", "reason"}`, where `reason` is the code above on a refused egress hop and `null` otherwise. On that hop `detail` has the form `reason: text` (the five older codes always started that way; the three newest are prefixed the same way, with the unchanged text after the prefix). Unknown future codes should degrade to the generic text.

**Why the exit could not open a host.** On the VPN tunnel (`/vpn/tunnel`) the exit answers `{"t":"open-failed","id":n}` when it cannot connect. It may add `"reason"`: `dns` (lookup failed), `refused`, `timeout` or `no-route`. The service puts the reason on the `[VpnProxy] open ... failed through the exit` log line. A frame with no reason (an older Client) is logged as before, and any other value is logged as `reason not recognised` without being repeated.

**Compute-share relay.** The host agent calls this host's own loopback `/v2` and `/play` for a paired phone, with `X-Vardy-Pop-Proxy` set to the relay tunnel, so page and stream traffic leaves from the phone and not from the host PC's network (Chrome's own Google infrastructure hosts, see `PopProxyDirect`, still leave the host directly, as before). Those calls are not subject to the rule above: the agent replaces whatever `X-Vardy-Vpn` the guest sent with `0`, and never routes a relayed call through this host's own VPN exit. A guest could already send `X-Vardy-Vpn: 0` itself, so this grants nothing new; it stops a host with no profile from answering every relayed call with `503 no vpn profile on this local-service`. Covered by `ComputeHostAgentTests.RelayedCall_IsMarkedAsNotUsingTheHostsOwnNetwork_WhateverTheGuestSent` and `VpnClientLiaisonBusinessRuleTests.WhenAPairedPhoneRelaysACall_TheHostDoesNotRefuseIt_AndDoesNotUseItsOwnExit`.

The 503 is returned before any plugin runs, so a refused request never starts Chrome. The success response does not say which route was used; a Client that wants VPN knows it was the exit because the alternative is a 503.

## Split of work

### Must run on the desktop (LocalService + Chrome)

1. Open the MP match URL in a real Chrome-family browser process (the Playwright-installed `chromium` by default; no `--enable-automation`).
2. Survive JS navigation to the player + `player.html` iframe.
3. Select a chip when the client asked for a named stream.
4. Observe the real `.m3u8` request and the **rewritten** media requests (`_s2=` / `video/mp2t`).
5. Return playlist URL, iframe `Referer`/`Origin`/`User-Agent`, and sample rewritten segment URLs.

### Can run on phone / TV / desktop app (HttpClient)

1. `GET` the playlist with a Chrome UA. Referer is optional for some CDNs; send it anyway.
2. Parse `#EXTM3U` even when `Content-Type` is `text/html`.
3. Probe a **rewritten** segment URL with the same headers (include `Origin`). Do not GET playlist-relative `*.json`.

### Still not client-capable without more LocalService work

- Generating the next rewritten segment URL (hosts and decoy extensions rotate in page JS).
- Playing the origin playlist’s listed segments as MPEG-TS.
- A LAN HLS proxy if TV players cannot use rewritten URLs. Not in this drop; `/v2` hands the playlist back instead.

## How LocalService implements the browser step

1. Resolve the browser: an explicit `Chrome:ExecutablePath` or `CHROME` (it always wins; a missing file fails with 422), then the Playwright-installed full `chromium` under `PLAYWRIGHT_BROWSERS_PATH`, then, as a last resort, OS-specific installed paths (Chrome, then Chromium, then Edge).
2. `Process.Start` with a throwaway `--user-data-dir`, `--remote-debugging-port`, `--exclude-switches=enable-automation`, and `--disable-blink-features=AutomationControlled`. Start tab is `about:blank`. Append `--dns-over-https-mode=automatic` and `--dns-over-https-templates=https://{ip}/dns-query` only when `X-Vardy-Doh` is `1` and `X-Vardy-Doh-Resolver` parses as an IP. A missing `X-Vardy-Doh` header, or `0`, means system DNS, so those flags are not passed. When `X-Vardy-Pop-Proxy` is accepted, do not pass `--dns-over-https-mode` or `--dns-over-https-templates` on that launch.
3. Wait until `http://127.0.0.1:{port}/json/version` is up.
4. Attach a **Network/Page/Input-only** CDP session (not Playwright `ConnectOverCDP`). Playwright enables Runtime and live MP tabs wipe to `about:blank`.
5. `Page.navigate` to the match URL. Capture `.m3u8` from Network events. Click the viewport via `Input.dispatchMouseEvent`. `Runtime.evaluate` is only used when `listOnly` or a named chip is requested.
6. Kill the Chrome process tree and delete the profile when the request ends.

## POST /dns

Same stream-viewer Auth0 requirement as `POST /v2`.

```http
POST /dns
Authorization: Bearer <Auth0 access token>
Content-Type: application/json
```

```json
{ "enabled": true, "resolver": "1.1.1.1" }
```

| Field | Required | Notes |
| --- | --- | --- |
| `enabled` | yes | `true` enables DoH. `false` uses system DNS. |
| `resolver` | when `enabled` is true | IP address. The launch template is `https://{ip}/dns-query`. |

This closes the long-lived Playwright browser so the next `GET /play` launches with that template. `POST /v2` does not read this preference; each `/v2` request applies DoH only from `X-Vardy-Doh` and `X-Vardy-Doh-Resolver` on that request. When `X-Vardy-Pop-Proxy` is accepted on a relayed `/play` or `/v2` call, that pop proxy wins: do not pass `--dns-over-https-mode` or `--dns-over-https-templates` on that launch.

## Client routing

Prefer catalog fields: `resolutionStrategy: "v2"` or `source: "mp"` → `POST /v2` when `GET /health` includes `v2.chrome` (legacy `mp.chrome` still counts). Otherwise → `GET /play/{url}` for `v1` / `fb`.

Plugin packages (`Abstractions`, `V1`, `V2`) live in [Vardy-Party/Strategies](https://github.com/Vardy-Party/Strategies). The host does not package-reference them. [packaging/plugins.json](../packaging/plugins.json) names the DLLs a release copies beside the host. URL host sniffing is not used for plug-in choice.
