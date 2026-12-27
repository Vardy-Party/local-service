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

`GET /play` uses the same Auth0 gate. `GET /health` remains anonymous for discovery.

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

`POST /vpn/self-test` reports the same verdict on its `egress.probe` hop: every hop is `{"id", "ok", "detail", "reason"}`, where `reason` is the code above on a refused egress hop and `null` otherwise. On that hop `detail` has the form `reason: text` (the five older codes always started that way; the three newest are prefixed the same way, with the unchanged text after the prefix). Unknown future codes should degrade to the generic text.

**Why the exit could not open a host.** On the VPN tunnel (`/vpn/tunnel`) the exit answers `{"t":"open-failed","id":n}` when it cannot connect. It may add `"reason"`: `dns` (lookup failed), `refused`, `timeout` or `no-route`. The service puts the reason on the `[VpnProxy] open ... failed through the exit` log line. A frame with no reason (an older Client) is logged as before, and any other value is logged as `reason not recognised` without being repeated. Per-exit scoring (`exitScores` on `GET /vpn`) counts a failed open against the VPN server only when the answer carries one of these four reasons; without one the exit may not have dialled at all.

**Compute-share relay.** The host agent calls this host's own loopback `/v2` and `/play` for a paired phone, with `X-Vardy-Pop-Proxy` set to the relay tunnel, so page and stream traffic leaves from the phone and not from the host PC's network (Chrome's own Google infrastructure hosts, see `PopProxyDirect`, still leave the host directly, as before). Those calls are not subject to the rule above: the agent replaces whatever `X-Vardy-Vpn` the guest sent with `0`, and never routes a relayed call through this host's own VPN exit. A guest could already send `X-Vardy-Vpn: 0` itself, so this grants nothing new; it stops a host with no profile from answering every relayed call with `503 no vpn profile on this local-service`. Covered by `ComputeHostAgentTests.RelayedCall_IsMarkedAsNotUsingTheHostsOwnNetwork_WhateverTheGuestSent` and `VpnClientLiaisonBusinessRuleTests.WhenAPairedPhoneRelaysACall_TheHostDoesNotRefuseIt_AndDoesNotUseItsOwnExit`.

The 503 is returned before any plugin runs, so a refused request never starts Chrome. The success response does not say which route was used; a Client that wants VPN knows it was the exit because the alternative is a 503.

### Measuring VPN servers (`/vpn/measure`)

LocalService can try the server in use and about six near the viewer and recommend one (issue 94). It changes nothing itself. LocalService runs no tunnel of its own: **the exit device runs the measurement tunnels**. The frames, status fields and the rules for both sides are section 8 of the VPN / local-service protocol, `docs/protocol/vpn-localservice-protocol.md` in the Client repository; this section says how this service applies them.

- `POST /vpn/measure`, with `X-Vardy-Connection` and `X-Vardy-Tunnel-Token`: only the exit owner may ask, and **asking says that nothing is playing on this exit**. `202` starts it. It presents the tunnel token, so it is refused with `426` in clear from another machine, as the other routes carrying secrets are. `401 {"error":"not-the-exit-owner"}`, else `409` with `already-running`, `playing` (a `/play` or `/v2` request is running), `exit-not-ready`, `exit-cannot-measure`, `no-scraper`, `browser-installing` or `too-few-recent-links` (fewer than 4 sites resolved in the last 6 hours).
- `DELETE /vpn/measure` (tunnel token) stops it. A Client must send it when playback starts (CLI-MSR-07). It answers `200` whether or not a run is under way. A `/play` or `/v2` request, or the claim changing, also stops it.
- `GET /vpn` gains `measurement` (null until one has started): `state` (`running`, `done`, `cancelled`, `failed`), `reason`, `startedAtUtc`, `finishedAtUtc`, `samples`, `current`, `servers` (`server`, `city`, `country`, `readable`, `tried`; `tried` is 0 for a server no tunnel started to) and `recommended` (`server`, `city`, `country`, `endpoint`, `publicKey`, `change`, `reason`: `better`, `current-good-enough` or `none-readable`). `current` is a server name, and `servers` lists the server in use first, then the others in the order tried. `reason` is null, or `playback-started`, `stopped`, `exit-changed`, `timed-out` (`cancelled`), `current-server-unknown`, `relay-list-unavailable`, `no-server-measured`, `error` (`failed`); a `done` run has null or `timed-out`.

A link counts for a server only when it resolves **and** its playlist (and a master's first variant) can be read through that server; no media segment is read beyond what resolving the link fetches, and none reaches a player. At most two links resolve at once. If the run's 20 minutes end, it is `done` with reason `timed-out` and a recommendation from the servers already finished (the current one and at least one other), else `cancelled`. `change` is true only when the current server reads under 70% of the best one's count. If every server reads under a quarter of the links, six more are tried. Only `/play` links are sampled.

The current server is measured through the live exit, never through a second tunnel to it; which server that is comes from the provider's exit check, so only that provider's profiles can be measured. The check is repeated before each tunnel: if the server has changed, the run stops with `exit-changed`.

**Measurement tunnels.** A carrier that is the exit itself and can run a second tunnel connects to `/vpn/tunnel` with `X-Vardy-Carrier-Features: measure`. Without it `POST /vpn/measure` answers `exit-cannot-measure` and no measurement frame is ever sent; Clients released before this send no such header. For each other server, one at a time, LocalService sends `measure-open{id,publicKey,endpoint}` (never the profile or a key), waits up to 25 s for `measure-opened` or `measure-failed{reason}`, sends its relay opens with `tunnel: id`, and then `measure-close`, waiting up to 5 s for `measure-closed`.

- `measure-failed` with `busy`, `bad-peer`, `start-failed`, an unknown reason, or no answer: that server is not measured (`tried: 0`) and the run goes on. If no other server could be measured, the run is `failed` with `no-server-measured`, gives no recommendation and does not try six more. `playing` stops the run (`playback-started`); `not-exit` stops it (`exit-changed`).
- `measure-closed` the exit sends by itself: `playing`, `claim-ended` and `live-changed` (the exit's live tunnel stopped, restarted or changed profile) stop the run; after `time-limit` or `tunnel-exited` the server's remaining links fail. A tunnel still starting is ended the same way: the first three stop the run, any other reason leaves that server unmeasured. Nothing is ever carried over the live tunnel or the direct network instead.
- A dropped carrier fails whatever is waiting on it and stops the run (`exit-changed`).

Every server's traffic passes the same host and port rules here (the ad and tracker blocklist, no privileged ports), and crosses the same exit device, which holds measurement opens to the same dial cap as live ones.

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
