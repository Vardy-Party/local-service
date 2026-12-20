# MP Chrome on your machine

LocalService has a **second play protocol** for **V2** match pages. **V1/FB** pages stay on `GET /play/{url}`. V2 pages use **`POST /v2`**, which starts a real browser process with `Process.Start`. It prefers the full **`chromium`** build that Playwright installed under `PLAYWRIGHT_BROWSERS_PATH`; an explicit `CHROME` / `Chrome:ExecutablePath` overrides it; an installed Chrome / Chromium / Edge found by auto-detect is the last resort. V1 uses `chromium_headless_shell`, so a host that runs both installs both builds.

A Playwright-*launched* Chromium sets `navigator.webdriver`. Live V2 pages then wipe the tab to `about:blank` before any `.m3u8` is requested. So `/v2` never launches the browser through Playwright: it `Process.Start`s the browser itself (headless=new when `Chrome:Headless` is true) and attaches **Network-only CDP** (not Playwright `ConnectOverCDP`). `--remote-debugging-port` would otherwise imply `--enable-automation`; `/v2` passes `--exclude-switches=enable-automation`.

Read this file to run the work on a desktop. The request/response contract is in [V2_PROTOCOL.md](./V2_PROTOCOL.md). The plugin DLLs that implement the browser step are copied beside the host from [packaging/plugins.json](../packaging/plugins.json). The host project does not package-reference them.

## What you need locally

- .NET 11 SDK
- This repo on the PR branch (not `main` until it merges)
- Nothing to install by hand while `Playwright:InstallBrowserOnStartup` is `true` (the default). On start the service installs, **in the background after it is already listening** (`/health` reports `browserReady=false` and `/play` and `/v2` answer a retryable 503 until it ends), the Playwright browsers (`playwright install chromium`: the full `chromium` build for V2 and the headless shell for V1, side by side) when **either** build is missing, so an upgraded host gets the full build on its next start and a host with both downloads nothing. Offline hosts: run `playwright install chromium` once with internet access, or set `CHROME` / `Chrome:ExecutablePath`. Google Chrome / Chromium / Edge is only a last-resort fallback when no Playwright `chromium` is found.
- A LAN client (phone / TV / desktop app) is optional for the first check — `curl` is enough

The Linux Snap installs the Playwright Chromium build into its persistent common data on first launch. The Snap does not override the host library path, so both V1 and `/v2` use compatible system libraries.

| OS | Typical installed Chrome path (last-resort auto-detect) |
| --- | --- |
| Windows | `C:\Program Files\Google\Chrome\Application\chrome.exe` |
| Linux | `/usr/bin/google-chrome-stable` or `/usr/bin/google-chrome` |
| macOS | `/Applications/Google Chrome.app/Contents/MacOS/Google Chrome` |

Override with environment variable `CHROME` or `appsettings` `Chrome:ExecutablePath`. An explicit path always wins; if the file does not exist, `/v2` fails with HTTP 422 and does not fall back to another browser.

## Checkout and build

```bash
git clone https://github.com/Vardy-Party/local-service.git
cd local-service
dotnet restore VardyParty.LocalService.slnx
dotnet build VardyParty.LocalService.slnx -c Debug
dotnet test VardyParty.LocalService.slnx -c Debug --filter "Category!=Integration"
```

Strategy naming in code and docs is **V1/FB** and **V2**.

The Chrome fixture test is `[Trait("Category","Integration")]` in **Strategies** `V2.Scrape.Tests`. Run it when Chrome is installed:

```bash
dotnet test ../Strategies/VardyParty.LocalService.V2.Scrape.Tests -c Debug --filter "Category=Integration"
```

## Run LocalService as a console (best for first bring-up)

Do **not** install the Windows service until `POST /v2` works in a console. A console lets you see the browser (if headed) and the logs.

Auth0 **Domain** + **Audience** are required (same tenant as the Client). Set via user-secrets or env (`AUTH0_DOMAIN` / `AUTH0_AUDIENCE`). See [DEVELOPMENT.md](../DEVELOPMENT.md#auth0-required).

```bash
dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj
```

Listen port is the first free value in `5019, 5137, 5273, 5417, 5573`. Confirm:

```bash
curl -s http://127.0.0.1:5019/health
```

You want `"v2.chrome"` in `capabilities` (plus the existing `play.stream` / `v2`). The client also accepts the older names `mp.chrome` and `mp`.

### Headed vs headless

`appsettings.json` defaults `Chrome:Headless` to `true` so a Windows service / systemd unit can run without a desktop session.

`appsettings.Development.json` sets `Chrome:Headless` to `false`, so **from-source** (`run-from-source.ps1`) shows a real Chrome window and any player/ad popups. That is intentional for debugging anti-bot wipes — not a packaging default.

On **your** interactive machine, if a live MP page wipes or never emits `.m3u8`, run headed:

```json
"Chrome": {
  "Headless": false,
  "ExecutablePath": null
}
```

Or for a one-off console:

```bash
# PowerShell
$env:Chrome__Headless = "false"
dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj
```

```bash
# bash
Chrome__Headless=false dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj
```

A Chrome window will flash per `/v2` request and then exit.

## Call `POST /v2`

Body is JSON (this is the protocol difference vs V1/FB `GET /play/...`). `/v2` and `/play` require an Auth0 access token (`Authorization: Bearer …`). `/health` does not. After the plugin starts, the host writes NDJSON (`Accept: application/x-ndjson`).

```bash
curl -sS -N -X POST http://127.0.0.1:5019/v2 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"pageUrl":"https://www.example.test/football/match.html","stream":"Chip A"}'
```

Useful fields in a 200 body:

- `url` — CDN `.m3u8` the **client** can GET
- `requestHeaders` — `user-agent`, `referer`, `origin` from the player iframe
- `streams` / `selectedStream` — chip labels
- `rewrittenSegments` — live `video/mp2t` URLs the browser actually fetched (not playlist-relative `*.json`)
- `clientCapable.getPlaylist` — `true` when `url` is set
- `clientCapable.getPlaylistRelativeSegments` — always `false` for MP
- `browser.wipedToAboutBlank` — `true` means anti-debug still fired

List chips without waiting for media:

```bash
curl -sS -N -X POST http://127.0.0.1:5019/v2 \
  -H "Authorization: Bearer $TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"pageUrl":"https://www.example.test/football/match.html","listOnly":true}'
```

The StreamProbe console does the same thing without the HTTP host (opt-in build, needs the V2 scrape plugin package; see DEVELOPMENT.md, "Running the consoles locally"):

```bash
dotnet run -p:BuildStreamProbe=true --project VardyParty.LocalService.StreamProbe -- --v2 "https://www.example.test/football/match.html" --stream "Chip A"
```

Use a real match URL from the API when you try this live.

Give `/v2` about **60 seconds**. Opening Chrome, waiting for chips, and capturing HLS is slower than `GET /play`.

## What the client should do after `/v2`

Phone / TV / desktop **do not** need a browser. After LocalService returns:

1. `GET` `url` with Chrome `User-Agent`. Send `Referer` + `Origin` from `requestHeaders` when present.
2. Treat the playlist as real HLS (`#EXTM3U` / `#EXTINF`) even if `Content-Type` is `text/html`.
3. **Do not** health-check or play playlist-relative `*.json` on the playlist CDN host. Those 302 to HTML.
4. Health-check a URL from `rewrittenSegments` instead, using the same headers (including `Origin`). Those hosts rotate and use decoy extensions (`.exe`, `.swf`, …) with `Content-Type: video/mp2t`.

5. Read `streams` / `selectedStream`. The first `/v2` starts playback; enqueue every other chip and call `/v2` again with `stream: "Chip B"` (one Chrome pass each — LocalService is single-threaded).

Playback of the raw CDN playlist on TV will still fail for segments until the player uses rewritten URLs or LocalService grows a LAN HLS proxy. Getting the **m3u8** is the client-capable step this endpoint is built for.

V1/FB and other classic sites: keep using `GET /play/{escapedUrl}`.

## Config reference

| Key | Default | Meaning |
| --- | --- | --- |
| `Chrome:Headless` | `true` | `--headless=new` when true. Windows keeps Chromium's process sandbox (no `--no-sandbox`). |
| `Chrome:ExecutablePath` | unset | Full path to a browser executable. Overrides the Playwright `chromium`; a missing file gives 422 |
| env `CHROME` | unset | Same override as executable path |

The browser order is: explicit `Chrome:ExecutablePath` / `CHROME`, then the Playwright-installed full `chromium` under `PLAYWRIGHT_BROWSERS_PATH` (V2 does not use `chromium-headless-shell`, which is V1's), then an installed Chrome / Chromium / Edge. `/v2` must not *launch* Chromium through Playwright.

## Linux Snap

The Snap runs LocalService as a daemon. On first launch it downloads Playwright Chromium (for `GET /play`) into `$SNAP_COMMON/browsers`, which is `/var/snap/vardyparty-local-service/common/browsers`. `POST /v2` uses the full Playwright `chromium` build from the same folder, so nothing needs installing on the host. The snap sets no `Chrome__ExecutablePath`; set `CHROME` / `Chrome:ExecutablePath` only to override it.

## Troubleshooting on your machine

| Symptom | What to check |
| --- | --- |
| HTTP 422, no browser found, or an explicit browser path that does not exist | Fix or remove `CHROME` / `Chrome:ExecutablePath` (a missing explicit path never falls back), let the service install Playwright `chromium` (not only the headless shell), or install Chrome |
| HTTP 409, `wipedToAboutBlank` | Confirm the logs show the browser source and file name you expect (a full `chromium`, not the headless shell). Do not open DevTools on that tab. `/v2` must not use Playwright `ConnectOverCDP`. Try `Headless: false`. DoH follows the client (`X-Vardy-Doh` / `X-Vardy-Doh-Resolver`); missing header means system DNS. |
| HTTP 404, no m3u8 | Match not live / countdown, wrong chip, or HLS only in a player popup/iframe. `/v2` blocks ad/popunder hosts and must not `--block-new-web-contents`. Try `--list` / `listOnly`. |
| Client health fails on `.json` | Expected. Probe `rewrittenSegments` with iframe `Origin`. |
| `/v2` times out from the app | Raise the HTTP timeout to ≥ 60s for this endpoint only. `GET /play` can stay shorter. |
| Service on Windows Session 0 | Headed Chrome will not show. Use a console for debugging; keep `Headless: true` for the installed service. |

## After it works in a console

Use the existing Windows / Linux service install docs in [DEVELOPMENT.md](../DEVELOPMENT.md) and [README.md](../README.md). Keep `Chrome:Headless` true for the service. The client discovers LocalService on the LAN the same way as before; it calls `POST /v2` when health advertises `v2.chrome` (legacy `mp.chrome` still counts).
