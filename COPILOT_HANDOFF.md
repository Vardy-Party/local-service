# Copilot Handoff — VardyParty Local Service

## What this project is

A self-hosted .NET 11 ASP.NET Core companion service that replaces the Cloudflare Worker’s
`GET /play/:url` endpoint. It runs on the same LAN as the client application, advertises itself
via mDNS and UDP broadcast, and resolves stream URLs from sports-streaming pages.

Repository: [Vardy-Party/local-service](https://github.com/Vardy-Party/local-service).

## Current state (as of September 2026)

### Solution structure

```text
M3U8-resolver/
  VardyParty.LocalService.slnx
  VardyParty.LocalService/              ASP.NET Core host (LAN discovery, /health, /play, /v2)
  VardyParty.LocalService.Client/       Discover + call the local service (NuGet)
  VardyParty.LocalService.Tests/        CI unit / WebApplicationFactory tests
  VardyParty.LocalService.TestClient/   Manual LAN discovery probe
  VardyParty.LocalService.StreamProbe/  Opt-in V1/V2 stream probe (needs plugin packages)
  VardyParty.LocalService.MpClientProbe/ Manual /v2 NDJSON client probe
  VardyParty.LocalService.PlayClientProbe/ Manual /play + /v2 client probe
  docs/V2_CHROME.md                     V2 Chrome bring-up
  docs/V2_PROTOCOL.md                   POST /v2 contract
```

V1/FB Playwright scrape and V2 system-Chrome scrape live in the separate plugins
repository ([Vardy-Party/Strategies](https://github.com/Vardy-Party/Strategies)). A release copies those plugin DLLs beside this host ([packaging/plugins.json](packaging/plugins.json)). The host does not package-reference them:

| Package | Role |
|---|---|
| `VardyParty.LocalService.Abstractions` | Shared models (`MpPlayRequest` / `MpPlayResult`) and plugin contracts |
| `VardyParty.LocalService.V1` / `.V1.Scrape` | V1/FB strategy + Playwright scrape plugin |
| `VardyParty.LocalService.V2` / `.V2.Scrape` | V2/MP strategy + system Chrome scrape plugin |
| `VardyParty.LocalService.Client` | LAN discovery + `GET /play` / `POST /v2` client |

```mermaid
flowchart LR
  Client[LocalServicePlayClient]
  Host[LocalService host]
  Client -->|GET /play| Host
  Client -->|POST /v2| Host
  Host --> Plugins[Plugin DLLs beside the host]
```

### Important host files

| File | Purpose |
|---|---|
| `VardyParty.LocalService/Program.cs` | DI, CORS, Playwright first-run install, `/health`, `/play`, `/v2` |
| `VardyParty.LocalService/StrategyPlugins.cs` | Loads plugin DLLs copied beside the host and calls `Register`, `StreamAsync`, and `Begin` |
| `VardyParty.LocalService/Discovery/*` | UDP / mDNS / firewall helpers |
| `VardyParty.LocalService/appsettings.json` | Playwright + Chrome options + Auth0 placeholders |
| `VardyParty.LocalService/Auth/` | Auth0 JWT + stream-viewer policy for `/play` and `/v2` |

### Package restore

`NuGet.config` uses `nuget.org` and `github-vardy-party` (GitHub Packages). CI authenticates with
repo secrets **`NUGET_GITHUB_TOKEN`** (`read:packages` PAT) and **`NUGET_GITHUB_USERNAME`**
(owner of that PAT). Workflows write credentials into `NuGet.config` at runtime so `<clear />`
does not drop auth. `GITHUB_TOKEN` alone usually 403s for packages published from the plugins repo.

Do **not** commit a hard-coded sibling path such as `../Strategies/artifacts/nuget`. For local
plugin packs, add a user-level source:

```powershell
dotnet nuget add source "C:\path\to\Strategies\artifacts\nuget" --name plugins-local
```

## Endpoints

| Method | Path | Strategy |
|---|---|---|
| `GET` | `/health` | Anonymous — `{ status, version, capabilities }` — `version` is the LocalService package semver |
| `GET` | `/play/{*url}?stream=` | Auth0 Bearer required — V1/FB via Playwright (`V1ScrapePlugin`) |
| `POST` | `/v2` | Auth0 Bearer required — V2 via the Playwright-installed `chromium` (or an explicit/installed Chrome; v2 plugin DLL, NDJSON) |

Error responses for unhandled execution failures return a stable `{ "error": "..." }` object only.
Exception type/message stay in server logs.

`ASPNETCORE_ENVIRONMENT=Testing` (or `Testing:SkipLanHost=true`) skips LAN bind, discovery,
scrape plugin registration, and browser install so `WebApplicationFactory` tests can run in CI.

## Client routing

`LocalServicePlayClient.ResolveAsync` chooses `GET /play` vs `POST /v2` from catalog
`resolutionStrategy` / `source`. Strategy `v2`, or source `mp` when strategy is omitted, posts
NDJSON to `/v2` and copies `RewrittenSegments` and `Streams` onto `PlayResult`. An explicit `v1`
or `fb` strategy stays on `GET /play`. `SupportsV2ChromeAsync` is true for `v2.chrome` and the
legacy name `mp.chrome`.

## How to run locally

```powershell
dotnet restore VardyParty.LocalService.slnx
dotnet build VardyParty.LocalService.slnx
dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj
dotnet test VardyParty.LocalService.Tests/VardyParty.LocalService.Tests.csproj
```

See [DEVELOPMENT.md](./DEVELOPMENT.md), [docs/V2_CHROME.md](./docs/V2_CHROME.md), and
[docs/V2_PROTOCOL.md](./docs/V2_PROTOCOL.md).

## Discovery protocol

### mDNS

Advertises `_vardy-party-api._tcp.local`.

### UDP broadcast fallback

Client sends:

```json
{"type":"vardy-party-discovery","version":1}
```

Service replies with HTTP port and instance id (see `DiscoveryProtocol` in the Client package).
