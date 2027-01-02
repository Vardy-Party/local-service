# Local Development

## Prerequisites

- **.NET 11 SDK** (11.0.100 or a later 11.0 feature band). The root `global.json` pins it, and CI reads the same file via `actions/setup-dotnet` `global-json-file`, so a machine that only has SDK 10 gets a clear "install SDK 11" error.
- **PowerShell** (`pwsh` or Windows PowerShell for Windows)
- Git
- For `POST /v2`: nothing to install by hand. On start the service installs the Playwright browsers (`playwright install chromium`: the full `chromium` build for V2 and the headless shell for V1, side by side) when **either** build is missing, so an upgraded host gets the full build on its next start and a host with both downloads nothing. Offline hosts: run `playwright install chromium` once with internet access, or set `CHROME` / `Chrome:ExecutablePath`. `/v2` prefers the full build; an installed Google Chrome / Chromium / Edge is a last-resort fallback, and `CHROME` / `Chrome:ExecutablePath` overrides both.

V2 local bring-up (headed Chrome, `curl`, chip list, what the client can GET): **[docs/V2_CHROME.md](docs/V2_CHROME.md)**. Protocol vs `GET /play`: **[docs/V2_PROTOCOL.md](docs/V2_PROTOCOL.md)**.

## Quick Start

### 1. Clone and restore

```bash
git clone https://github.com/Vardy-Party/local-service.git
cd local-service
dotnet restore VardyParty.LocalService.slnx
```

The projects in `VardyParty.LocalService.slnx` restore from nuget.org. The host does not `PackageReference` plugins. A release copies those plugin DLLs next to the host from the versions in [packaging/plugins.json](packaging/plugins.json).

#### Running the consoles locally (with locally packed Strategies)

The consoles live in this repo; the scraping code they call lives in [Vardy-Party/Strategies](https://github.com/Vardy-Party/Strategies) and arrives only as NuGet packages. No console references Strategies or Client source, so there is no sibling-checkout coupling.

| Console | Needs plugin packages | What it is for |
| --- | --- | --- |
| `VardyParty.LocalService.StreamProbe` | yes (`V1.Scrape`, `V2.Scrape`) | In-process probe: `--v1` page URLs, `--v2` match page chips, playlist health, optional `--play <ffmpeg>` decode, optional own WireGuard tunnel (`--vpn-conf` + `--wireproxy`). Opt-in build. |
| `VardyParty.LocalService.PlayClientProbe` | yes (`V1.Scrape`) | Calls a running service's `GET /play` or `POST /v2` over HTTP and probes the returned playlist with and without the soak headers. Not in the solution. |
| `VardyParty.LocalService.MpClientProbe` | no | Calls a running service's `POST /v2` the way the Client does (NDJSON) and prints each line with timings. |
| `VardyParty.LocalService.TestClient` | no | LAN discovery check (UDP probe, `/health`). |

The default solution build and CI never restore plugin packages: `StreamProbe` compiles to an empty library unless you pass `-p:BuildStreamProbe=true`, and `PlayClientProbe` is not in the solution.

To run against Strategies packs you built locally, pack Strategies into a folder (`dotnet pack -c Release -o <dir>` in the Strategies checkout; give the packs a prerelease version such as `0.1.24-local.1`), then point the probe at that folder and version. The folder is a restore source only; nothing is committed:

```powershell
dotnet run -p:BuildStreamProbe=true `
  -p:RestoreAdditionalProjectSources=<dir-with-nupkgs> `
  -p:V1ScrapeVersion=0.1.24-local.1 -p:V2ScrapeVersion=0.1.35-local.1 `
  --project VardyParty.LocalService.StreamProbe -- --v1 https://www.example.test/live/page.html
```

Per page (V1) or match page (V2) the probe prints one parsable `SUMMARY` line at the default log level, before the `RESULT` line of a V1 page and after the chips' `RESULT` lines of a V2 page:

```text
SUMMARY mode=v1 host=pages.example.test frames=3 clicked=0/7 filter-failed=6 failed-hosts=ads.example.test(4+2pending),cdn.example.test(2) pageload=2336ms elapsed=23046ms playlist=none plugins=Abstractions@0.2.10+c74acae,V1@0.1.8+c74acae,V1.Scrape@0.1.24+c74acae
```

`clicked=N/M` is the selector/poster click tracker (clicks that landed out of those tried), `filter-failed` and `failed-hosts` are the request failures per host the V1 plugin reports (the plugin does not report blocked/allowed counts), `pageload` is when navigation completed, `elapsed` is the whole run, `playlist=found(<how>)` says how the playlist was found, and `plugins` lists the loaded packs with their informational versions. Only host names are printed, never URLs or query strings. V2 events carry no click or request diagnostics, so those fields read `n/a` in `--v2` runs.

Without the two version properties the pins in `packaging/plugins.json` are used, restored from the `github-vardy-party` feed (authenticate it as in `NuGet.config`). `--v2` uses the Playwright `chromium` (or an installed Chrome as a last resort). For `--vpn-conf <wg.conf>` supply your own `--wireproxy <exe>`; use a second WireGuard profile, never the one the Client uses, and do not commit or paste profiles. Output goes through a redactor, but review it before pasting it anywhere. Build with `-c Debug` while a source LocalService is running, so its binaries are not replaced.

Alternatively keep a git-ignored `NuGet.local.config` with an extra source for the folder and pass `--configfile NuGet.local.config` to `dotnet restore`.

### 2. Build

```bash
dotnet build VardyParty.LocalService.slnx -c Debug
```

### 3. Run locally

#### As a console application (from source)

Preferred wrappers (self-locating; `--no-launch-profile` so discovery ports `5019+` are used):

```powershell
pwsh ./scripts/run-from-source.ps1
# optional: -Configuration Release
```

```bash
chmod +x ./scripts/run-from-source.sh   # once
./scripts/run-from-source.sh
# optional: --configuration Release
```

Or invoke `dotnet` directly:

```bash
dotnet run --project VardyParty.LocalService/VardyParty.LocalService.csproj --no-launch-profile
```

##### With the scraper plugins

The commands above build the host only, which answers `/play` and `/v2` with "plugin not registered". To build it with its plugins, put a [Strategies](https://github.com/Vardy-Party/Strategies) checkout in a folder named exactly `Strategies` next to this one and run, on Windows or Linux, from this repository's root:

```bash
dotnet build VardyParty.LocalService -c Release -p:WithPlugins=true
```

This builds the plugins named in [packaging/plugins.json](packaging/plugins.json) and copies their assemblies next to the host, so `./scripts/run-from-source.sh --configuration Release --no-build` (or `pwsh ./scripts/run-from-source.ps1 -Configuration Release -NoBuild`) then runs with them. For a checkout elsewhere add `-p:PluginsRepo=<full path>`. The plugins are built from whatever that checkout has checked out, at its versions, not at the pins in `plugins.json`.

##### Source run for a LAN test with a VPN-on client

A source run is not the installed service account, so a Client with Use VPN on is refused (`/play refused ...: VPN is wanted (no vpn profile on this local-service)`, `VPN profile refused: local-service is not running as its service account`, which is an HTTP 403 on the `/vpn` profile calls) and an Android TV then shows "VPN is on but has no exit". The fix is `Vpn__DevUserProfile=true`, which switches to a separate developer profile store (details below). It is for source runs only and never for the installed service. The full env set for a LAN test:

```powershell
$env:Chrome__Headless = 'true'                      # no visible browser window
$env:Discovery__ManageFirewallRules = 'false'       # creates no firewall rules; open HTTP 5019-5573 and UDP 40129-40189 yourself
$env:Vpn__DevUserProfile = 'true'                   # developer VPN profile, so VPN-on clients are served
pwsh ./scripts/run-from-source.ps1 -Configuration Release
```

```bash
export Chrome__Headless=true Discovery__ManageFirewallRules=false Vpn__DevUserProfile=true
./scripts/run-from-source.sh --configuration Release
```

With `Discovery__ManageFirewallRules=false` the startup log says firewall management is off and no rules are created, so HTTP 5019-5573 (the HTTPS port is in this range) and UDP 40129-40189 must already be reachable. Start the run with these set, then let the Client connect: it uploads its VPN profile to the dev store on its first connection, and the first few `/play` calls before that upload may still be refused.

##### VPN when running from source

The VPN profile store is sealed to the service account (Network Service / LocalSystem on Windows, user `vardyparty` on Linux and macOS), so a source run as your own user refuses every `/vpn` profile call with a named 403 ("Run it as the installed service"). That seal is deliberate and is not weakened. To test VPN-gated `/play` and `/v2` resolving, the egress guard and VPN-routed fetches from source, opt in to the developer profile:

```powershell
$env:Vpn__DevUserProfile = 'true'   # or Vpn:DevUserProfile=true in appsettings.Local.json
pwsh ./scripts/run-from-source.ps1
```

- Off by default. A test scans every file git tracks (`git ls-files`; a plain file walk only when git is unavailable) and fails if any names the key (`Vpn:DevUserProfile`, `Vpn__DevUserProfile`, or a JSON, YAML or XML entry), so no shipped appsettings, launch settings, example file, MSIX manifest, snap, installer or CI file sets it, and a hard-coded assignment in `Program.cs` is caught too. Files are decoded by byte order mark (UTF-8, UTF-16, UTF-32). `bin`, `obj`, `.git` and `node_modules` are skipped at any depth; `docs`, `artifacts` and `browsers` (downloaded Playwright binaries) only at the repository root; `*.md` and the source files that define or describe the key are skipped. Your own git-ignored `appsettings.Local.json` and shell environment are not tracked, so they are not scanned: setting the key there is the documented opt-in and does not fail `dotnet test`.
- The profile and its key live in a separate user-owned store, never the service store: `%LOCALAPPDATA%\VardyParty.LocalService.Dev\vpn-profile.dat` on Windows, `$XDG_DATA_HOME` or `~/.local/share/vardyparty-local-service-dev/vpn-profile.dat` on Linux and macOS. `Vpn:ProfilePath` overrides it, except a path that resolves to the service profile or anywhere under its directory, which is ignored with a warning in favour of the dev default. The comparison canonicalises both sides first, so `..`, a `\\?\` prefix, 8.3 short names, junctions and symbolic links (such as macOS `/var` -> `/private/var`) are all caught; any UNC root and any device-prefixed name that is not a drive path is refused; case is ignored on Windows and macOS. The profile is AES-GCM encrypted, but the key beside it (DPAPI current-user on Windows, a 0600 file elsewhere) is usable by your own account, so it is not sealed against other processes you run. Do not use it on a shared machine.
- The `vpn` capability is advertised and `/vpn` calls work as for the service. Startup logs one warning (`VPN dev profile mode: ...`) with the store path only, never the key or the profile.
- The real service account ignores the switch (it logs a warning and keeps the sealed store), so setting it by mistake on an installed service changes nothing.
- Without the switch, a source run answers `/vpn` profile calls with a 403 whose text names `Vpn:DevUserProfile` (`Vpn__DevUserProfile`) as the source-run option; that is the cue to enable it.
- In dev mode the Client uploads its VPN profile to this dev store, so the profile is whatever the Client last uploaded. Set the key before the run starts; it is read at startup.
- A source run with no stored profile answers `/play` and `/v2` with `503 {"error":"no vpn profile on this local-service"}` to any Client that wants VPN (the `X-Vardy-Vpn: 0` header is absent). It never serves them on your own network. To test without VPN, switch Use VPN off in the Client (it then sends `X-Vardy-Vpn: 0`); to test with VPN, enable the dev profile above. There is deliberately no bypass switch.
- Only one LocalService runs at a time: stop the installed service before a source run.
- Never write a profile, config or key into docs, logs, issues or commits.

#### As a Windows Service

##### Debug build (for local development)

```powershell
# Build & publish (Debug)
dotnet publish VardyParty.LocalService/VardyParty.LocalService.csproj `
  -c Debug `
  -r win-x64 `
  --self-contained true `
  -o ./artifacts/publish/debug/win-x64

# Copy installer script
Copy-Item scripts/install-service-windows.ps1 -Destination ./artifacts/publish/debug/win-x64/

# Run as Administrator
cd ./artifacts/publish/debug/win-x64
.\install-service-windows.ps1 -InstallDirectory 'C:\VardyParty.Dev'
```

##### Release build (production-like local testing)

```powershell
# Build & publish (Release)
dotnet publish VardyParty.LocalService/VardyParty.LocalService.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o ./artifacts/publish/release/win-x64

# Copy installer script
Copy-Item scripts/install-service-windows.ps1 -Destination ./artifacts/publish/release/win-x64/

# Run as Administrator
cd ./artifacts/publish/release/win-x64
.\install-service-windows.ps1 -InstallDirectory 'C:\Program Files\VardyParty\LocalService'
```

To uninstall:
```powershell
.\scripts/uninstall-service-windows.ps1
```

### Release Build Details

For a full release build matching CI pipeline outputs:

```powershell
# 1. Build & test the entire solution
dotnet build VardyParty.LocalService.slnx -c Release
dotnet test VardyParty.LocalService.slnx -c Release --no-build

# 2. Publish service with optimizations
dotnet publish VardyParty.LocalService/VardyParty.LocalService.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -o ./artifacts/publish/release/win-x64

# 3. Install locally
Copy-Item scripts/install-service-windows.ps1 -Destination ./artifacts/publish/release/win-x64/
cd ./artifacts/publish/release/win-x64
.\install-service-windows.ps1
```

The release build includes:
- Full optimizations (`-c Release`)
- Self-contained runtime (no .NET dependency on target machine)
- All dependencies bundled in the output directory
- Minimal file size and maximum performance

## Testing

### Run unit tests
```bash
dotnet test VardyParty.LocalService.slnx -c Debug --filter "Category!=Integration"
```

Live Chrome fixture (requires a browser V2 can find: Playwright `chromium` or installed Chrome; tests live in Strategies):

```bash
dotnet test ../Strategies/VardyParty.LocalService.V2.Scrape.Tests -c Debug --filter "Category=Integration"
```

### Run specific test
```bash
dotnet test VardyParty.LocalService.slnx -c Debug --filter "MethodName"
```

## Project Structure

- **VardyParty.LocalService** – Thin host. It loads plugin DLLs copied beside the executable (see [packaging/plugins.json](packaging/plugins.json)). It does not `PackageReference` those plugins.
- **VardyParty.LocalService.Client** – NuGet client library for connecting to the service

Portable plugin packages (`Abstractions` / `V1` / `V2` / `V1.Scrape` / `V2.Scrape`) are published from
[Vardy-Party/Strategies](https://github.com/Vardy-Party/Strategies). The private release copies the plugin DLLs next to this host. They are not restored as host package references.
- **scripts/** – Installation/management scripts for Windows, Linux, macOS

## Configuration

The service reads configuration from `appsettings.json` and platform-specific overrides (later sources win):
- `appsettings.Development.json` (development)
- Optional gitignored `VardyParty.LocalService/appsettings.Local.json` (copy from `appsettings.Local.json.example`). Loaded only when `ASPNETCORE_ENVIRONMENT` is not `Testing`. JWT is bound at startup — edit the file and restart. See [Local from-source Auth0](#local-from-source-auth0).
- User secrets (`dotnet user-secrets` — project id `vardyparty-localservice-auth0`) win over Local.json
- Environment variables (`Auth0__Domain`, `Auth0__Audience`, or Worker-style `AUTH0_DOMAIN` / `AUTH0_AUDIENCE` / `AUTH0_CLAIM_NAMESPACE`) and command-line / host `UseSetting` win over Local.json and user-secrets

### Auth0 (required)

LocalService validates the same Auth0 access tokens the Client already sends on `/play` and `/v2`
(via `Auth0ApiTokenHandler`). `/health` stays anonymous for LAN discovery.

| Setting | Purpose |
| --- | --- |
| `Auth0:Domain` | JWKS / login / issuer host (no scheme). Use the **custom Auth0 domain** (same as Worker `AUTH0_DOMAIN` / Client), not a stale `*.auth0.com` tenant when tokens use the custom `iss` |
| `Auth0:Audience` | API audience (must match Client + Worker) |
| `Auth0:ClaimNamespace` | Optional; roles/permissions under `{ns}/roles` and `{ns}/permissions` |
| `Auth0:RequiredRoleClaimType` | Optional Client-style role claim type |
| `Auth0:RequiredRole` | Default `stream-viewer` |
| `Auth0:RequiredPermission` | Default `read:streams` |

### Scrape health (`scrape.health`)

When the Client opts into stream data collection it sends `X-VP-Api-Base-Url` plus
match headers and its Bearer; LocalService POSTs telemetry to that API base.
Reporting is a no-op unless the base host is allowlisted.

| Setting / env | Purpose |
| --- | --- |
| `ScrapeHealth:AllowedApiHosts` | Exact hosts or leading-`.` suffixes (HTTPS only). Empty by default in shipped `appsettings.json`. |
| `SCRAPE_HEALTH_ALLOWED_API_HOSTS` | Comma-separated list merged into `AllowedApiHosts` by `merge-appsettings-auth0.ps1` (publish/install). Also loaded from `.env` via `Import-VpAuth0Env`. |
| `Auth0:Audience` | When this value is an `https://…` DNS URI, its host is added to the allowlist automatically. |

Audience alone is **not** enough when Client `HeadlessBaseUrl` (or the host sent as
`X-VP-Api-Base-Url`) differs from the Auth0 API identifier — for example a preview
Worker host vs a shared audience URL. Add every such host to
`SCRAPE_HEALTH_ALLOWED_API_HOSTS` / `AllowedApiHosts` (no real hostnames in source
or tests; use config / `.env` only).

Local from-source allowlist options (any one is enough; all fold into
`ScrapeHealth:AllowedApiHosts` before the allowlist is built):

| Option | How |
| --- | --- |
| `appsettings.Local.json` | `"ScrapeHealth": { "AllowedApiHosts": [ "preview.example.test", ".example.test" ] }` |
| Indexed env | `ScrapeHealth__AllowedApiHosts__0=…` (ASP.NET Core env binding) |
| Packaging-aligned CSV | Repo-root `.env` `SCRAPE_HEALTH_ALLOWED_API_HOSTS=host1,.suffix` — loaded by `Import-VpAuth0Env` / `run-from-source.sh` and expanded to indexed keys (Program also folds the CSV into configuration for systemd units that set only the CSV name) |

Packaged installs rely on the publish merge path (`merge-appsettings-auth0.ps1`) above.

Local Development setup (values must match Client user-secrets / Worker):

```powershell
cd VardyParty.LocalService
dotnet user-secrets set "Auth0:Domain" "<same as Client / Worker AUTH0_DOMAIN>"
dotnet user-secrets set "Auth0:Audience" "<same as Client>"
dotnet user-secrets set "Auth0:RequiredRoleClaimType" "<same as Client>"
dotnet user-secrets set "Auth0:RequiredRole" "stream-viewer"
```

Without Domain/Audience the host refuses to start (except `Testing` with auth bypass).

### Release packaging (MSIX / Snap)

Installer packaging, Auth0 injection, and signing run in M3U8-resolver from the published host packages and the plugin packages. This repo does not hold those secrets and does not create the GitHub Release. Values are applied to the published `appsettings.json` at release time — never commit real Domain/Audience to source.

| Secret | Required | Notes |
| --- | --- | --- |
| `AUTH0_DOMAIN` | yes | Custom login/JWKS host — same as Client / Worker |
| `AUTH0_AUDIENCE` | yes | Same as Client / Worker |
| `AUTH0_REQUIREDROLECLAIMTYPE` | no | Same as Client when used |
| `AUTH0_REQUIREDROLE` | no | Defaults to `stream-viewer` in appsettings |
| `AUTH0_CLAIM_NAMESPACE` | no | Optional namespaced roles/permissions |
| `AUTH0_REQUIRED_PERMISSION` | no | Defaults to `read:streams` |
| `SCRAPE_HEALTH_ALLOWED_API_HOSTS` | no* | Comma-separated hosts for `ScrapeHealth:AllowedApiHosts`. *Required for scrape-health when Headless/API host ≠ Auth0 Audience host. |

If `AUTH0_DOMAIN` or `AUTH0_AUDIENCE` is missing, packaging fails instead of shipping a
broken installer. Prefer syncing from a local `.env` (same pattern as the Client):

```powershell
copy .env.example .env   # fill Auth0 (+ scrape-health hosts + optional signing / NuGet)
pwsh scripts/sync-github-secrets-from-env.ps1
```

Then run **Release from public runtime** on M3U8-resolver.

### Local from-source Auth0

`scripts/run-from-source.ps1` and `scripts/run-from-source.sh` load Auth0 (+ optional
scrape-health allowlist) in this order:

1. Process env already set
2. Repo-root `.env` (`AUTH0_*`, `SCRAPE_HEALTH_ALLOWED_API_HOSTS`) via `Import-VpAuth0Env` / the shell loader — mirrors `AUTH0_*` → `Auth0__*` and expands the scrape CSV into `ScrapeHealth__AllowedApiHosts__N`
3. LocalService user-secrets (`vardyparty-localservice-auth0`) when Domain/Audience are still missing
4. Optional `VardyParty.LocalService/appsettings.Local.json` (see `appsettings.Local.json.example`)

Values must match the Client tenant/audience or `/play` and `/v2` return 401/403 while
`/health` and UDP discovery still succeed.

Which local install/publish entrypoints inject Auth0 into `appsettings.json` (via
`Import-VpAuth0Env` + `merge-appsettings-auth0.ps1`, then restore the source file):

| Script | Injects Auth0 / scrape hosts? |
| --- | --- |
| `scripts/build-and-install-msix.ps1` | Yes (`-AllowUserSecrets` / `-RequireDomainAudience`) |
| `scripts/install-service-windows.ps1` | Yes |
| `local-scripts/install-service-windows.ps1` | Yes |
| `scripts/ci-mock-installer.ps1` | Yes |
| `scripts/create-msix-only.ps1` | **No** — pack/sign only; use user-secrets, `appsettings.Local.json`, or an inject-capable script above |

### Local build of the installers (`scripts/build-local-release.ps1`)

`scripts/build-local-release.ps1` is **build-only**. It builds the LocalService installers from this checkout plus the plugins from a sibling `Strategies` checkout, so a developer can install a local-service that runs the plugin binaries they just built. It never uploads to R2, never creates a GitHub Release, never pushes NuGet packages to GitHub Packages, and never dispatches a workflow. Public installers (MSIX, snap) and their GitHub Release are cut by the M3U8-resolver release from the published Runtime and plugin packages; see [docs/INSTALLER_CHANNELS.md](docs/INSTALLER_CHANNELS.md).

```mermaid
flowchart LR
    S[../Strategies checkout] -->|dotnet pack| N[local-nuget/*.nupkg]
    M[packaging/plugins.json] -->|plugin ids| N
    H[host dotnet publish] --> P[publish dir]
    N -->|lib DLLs copied beside the host| P
    P --> I[Windows MSIX / Linux snap]
```

What it does:

1. Preflight: Auth0 values (from `.env`, then a prompt), snapcraft, the sibling `Strategies` checkout. On Windows it also checks the PFX, the Windows SDK and the Client user-secrets.
2. Patch-bumps the LocalService `Version` (and, on Windows, the Client `ApplicationDisplayVersion`). The bumps are left dirty; commit them before an M3U8-resolver release.
3. Packs the plugins from the `../Strategies` checkout into `local-nuget/` (git-ignored; that checkout is not modified). Full detail is in the plugins repo: [`AGENTS.md`](https://github.com/Vardy-Party/Strategies/blob/main/AGENTS.md) and [`README.md`](https://github.com/Vardy-Party/Strategies/blob/main/README.md). The host does not `PackageReference` these packages, so the script copies each pack's `lib` DLLs next to the published host, for the win-x64 MSIX layout and for the snap payload. With `-SkipPluginsPack` it reuses an earlier `local-nuget` pack. (It never pushes; package publishing is CI-only.)
4. Builds the installers with Auth0 injected through `merge-appsettings-auth0.ps1`, then restores `appsettings.json`.
5. Writes `provenance.json` into `artifacts/local-release/<timestamp>/`. It is a local build record (commit SHAs, the plugin versions shipped, artifact hashes); nothing reads it automatically.

| Host | A bare `pwsh ./scripts/build-local-release.ps1` builds |
| --- | --- |
| Windows | LocalService Windows MSIX, an arm64 snap through WSL, Client Windows MSIX and Android APK |
| Linux / WSL | The native snap for the host architecture (`linux-x64` on x86_64, `linux-arm64` on aarch64). Windows MSIX, the Client MSIX and the Android APK are skipped automatically, with a notice line. |

#### No publishing of any kind

The script never pushes to GitHub Packages (or any NuGet feed), never uploads to R2 and never creates a GitHub Release, so it needs no write token. The plugin packs it builds stay in `local-nuget/`. Publishing packages and installers belongs to CI and the M3U8-resolver release.

#### Linux / WSL builds

Prerequisites:

- **PowerShell 7** (`pwsh`). Inside WSL this means installing `pwsh` in the distro; Windows PowerShell and the Windows `pwsh` do not run the Linux half.
- **.NET 11 SDK** (the root `global.json` pins it).
- **snapcraft** (`sudo snap install snapcraft --classic`). The script runs `snapcraft pack --destructive-mode`, which installs the stage-packages with apt, so it needs **root or passwordless `sudo`**. Without either it still tries unprivileged and prints a warning. The apt index refresh is skipped in that case, and superseded `.deb` URLs then often fail with 404.
- **A sibling checkout named exactly `Strategies`** next to this repo (`../Strategies`). Linux file systems are case-sensitive, so `strategies` is not found; pass `-PluginsRepo <path>` for another location.
- **Auth0 values** in the repo-root `.env` (`AUTH0_DOMAIN`, `AUTH0_AUDIENCE`; see `.env.example`) or in the environment. The script prompts with `Read-Host` when they are missing.

```bash
# from the local-service checkout, with ../Strategies next to it
pwsh ./scripts/build-local-release.ps1
# output: artifacts/local-release/<timestamp>/vardyparty-local-service_<arch>-<version>.snap
```

Install the result with `sudo snap install --classic --dangerous <file>.snap`. An x64 snap needs this script on Linux or `pwsh` inside WSL: from a Windows host the script only produces the arm64 snap, by cross-building in WSL.

The host restores from nuget.org and the plugins come from `local-nuget/`, so the script needs no GitHub Packages credentials and does not touch your user NuGet config. The only time it reads a token is the `-SkipPluginsPack` fallback that downloads a plugin from the feed (read-only, `NUGET_GITHUB_TOKEN` with `read:packages`).

(`build-release-msix-pair.ps1` forwards to the same script.)

#### Running a second instance without answering for the first

`Discovery:Enabled` (env `Discovery__Enabled`, default `true`). `false` skips the UDP discovery replies, the mDNS advertisement and the firewall rule manager, while HTTP and HTTPS keep listening. With discovery off the instance creates **no firewall rules at all**, including the rules for its own HTTP and HTTPS ports, so those ports must already be reachable (it also no longer removes or re-creates the machine-wide `VardyParty*` rules the first instance depends on). Use it for a test instance on a machine that already runs a service (WSL mirrored networking shares ports and UDP with Windows), together with a free HTTP port. Anything other than `true`/`false` is ignored with a warning and discovery stays on. A conformance host (`Conformance:*`) has its own discovery settings and ignores this key.

#### Snap env (classic)

`snap/snapcraft.yaml` sets the following for the `service` daemon (Linux only; Windows and macOS installs are unaffected):

| Variable | Why |
| --- | --- |
| `ASPNETCORE_CONTENTROOT` | A snap daemon's cwd is not the payload dir; without it `appsettings.json` (Auth0 injected at release) and `appsettings.Local.json` are not found |
| `Discovery__ManageFirewallRules=false` | Disables `FirewallRuleService` for the snap on **every** OS the yaml is used on (not Windows-only). The Linux ufw / firewall-cmd / iptables paths are skipped, so HTTP 5019-5573 and UDP 40129-40189 must already be reachable through the host firewall for LAN discovery |
| `Playwright__InstallBrowserOnStartup=true` | Maps to `Playwright:InstallBrowserOnStartup` (default `true`). On a first start with no browsers, the ~620 MB Chromium download runs **in the background**: the service listens and answers `/health` at once with `browserReady=false` (`browser: "installing"`), and `/play` and `/v2` answer `503` with `Retry-After: 30` and `{"retryable":true}` until it finishes (`browserReady=true`). A snap that already has both builds skips the download. A failed install reports `browserReady=false`, `browser: "failed"` and is retried after 1, 5, 15 then every 30 minutes (requests proceed meanwhile: a system Chrome via `CHROME` may still work; `/v2` is not refused while `CHROME` or `Chrome:ExecutablePath` is set). The 503 gate runs after authentication, so a caller without a token still gets 401/403. Stopping during the download kills the Playwright driver the install started and clears its `__dirlock`; the next start resumes the install |
| `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | Runs .NET without ICU culture data (no ICU dependency in the snap) |
| `PLAYWRIGHT_HOST_PLATFORM_OVERRIDE` | `ubuntu22.04-x64` in the yaml (amd64). `build-local-release.ps1` rewrites it to `ubuntu22.04-arm64` for the arm64 snap (a Windows host cross-build or an arm64 Linux host); any other arm64 build must do the same |
| `PLAYWRIGHT_DRIVER_SEARCH_PATH` | Playwright driver ships inside the payload |

`LD_LIBRARY_PATH` is no longer set (the earlier snap yaml set it to the snap's multiarch lib dir). Playwright's Chromium is downloaded to `$SNAP_COMMON`, outside the snap.

This yaml is only the template for `build-local-release.ps1`. M3U8-resolver's `release-from-public-runtime` workflow builds from its **own** `snap/snapcraft.yaml`; syncing this file there needs the same arm64 `PLAYWRIGHT_HOST_PLATFORM_OVERRIDE` rewrite and removal of that workflow's `grep -q "LD_LIBRARY_PATH:.*${LIB_MULTIARCH}"` check.

## Troubleshooting

### LAN Clients Cannot Discover Service (After Windows Update)

**Symptoms:** Android TV, phones, or other LAN clients cannot find the service when running as a Windows Service, but it works fine in Visual Studio.

**Root Cause:** Windows Services run without elevation to create firewall rules. Firewall rules must be created at **install time** with administrator privileges.

**Solution:**

1. **Rebuild and publish:**
   ```powershell
   dotnet build VardyParty.LocalService.slnx -c Release
   dotnet publish VardyParty.LocalService/VardyParty.LocalService.csproj `
     -c Release -r win-x64 --self-contained true `
     -o ./artifacts/publish/release/win-x64
   ```

2. **Stop the current service:**
   ```powershell
   Stop-Service VardyPartyLocalService -Force
   ```

3. **Open PowerShell as Administrator and run the installer:**
   ```powershell
   # Right-click PowerShell and select "Run as Administrator", then:
   cd ./artifacts/publish/release/win-x64
   Copy-Item .\scripts\install-service-windows.ps1 -Destination .
   .\install-service-windows.ps1
   ```

   Expected output:
   ```
   ✓ HTTP firewall rule created (TCP 5019-5573, all profiles)
   ✓ UDP discovery firewall rule created (UDP 40129-40189, all profiles)
   Installed and started service 'VardyPartyLocalService' from 'C:\Program Files\VardyParty\LocalService'.
   ```

4. **Verify firewall rules were created:**
   ```powershell
   netsh advfirewall firewall show rule name="VardyParty*"
   ```

   Expected output:
   ```
   Rule Name                              Direction  Profile
   ──────────────────────────────────────────────────────────────
   VardyParty.LocalService HTTP           In         Private,Public
   VardyParty.LocalService UDP Discovery  In         Private,Public
   ```

5. **Test from a client on LAN:**
   - On your Android TV, phone, or another PC on the network
   - Open the VardyParty app and check for service discovery
   - Or manually test: `curl -k https://192.168.x.x:5020/health` (replace with your PC's IP; `-k` because the certificate is self-signed and Clients pin it instead of using a chain; the HTTP listener on 5019 is deprecated, see `docs/LOCALSERVICE_TLS.md`)

**Manual Firewall Rule Creation (if installer fails):**
   ```powershell
   # Run PowerShell as Administrator:
   netsh advfirewall firewall add rule name="VardyParty.LocalService HTTP" `
     dir=in action=allow protocol=tcp localport=5019-5573 `
     profile=private,public enable=yes `
     description="VardyParty.LocalService HTTP"

   netsh advfirewall firewall add rule name="VardyParty.LocalService UDP Discovery" `
     dir=in action=allow protocol=udp localport=40129-40189 `
     profile=private,public enable=yes `
     description="VardyParty.LocalService UDP Discovery"
   ```

### Service fails to start on Windows
1. Check the Windows Event Viewer: `Event Viewer > Windows Logs > System`
2. Run the service as a console app first to see logs:
   ```powershell
   dotnet VardyParty.LocalService.dll
   ```

### Port already in use
The service binds to a default port. Check if another instance is running:
```powershell
netstat -ano | findstr :PORT_NUMBER
```

### Changes not reflected after rebuild
1. Stop the service: `Stop-Service -Name VardyPartyLocalService`
2. Republish and reinstall

## Contributing

See [README.md](./README.md) for how Runtime packages are consumed into installers. Production installers are not built or released from this repo.

This repo does not build installers. CI is [ci.yml](.github/workflows/ci.yml). Host packages are [publish-runtime-nugets.yml](.github/workflows/publish-runtime-nugets.yml). Installer releases are cut from those packages in M3U8-resolver.

## Versioning

**Stored in:** `<Version>` in `VardyParty.LocalService/VardyParty.LocalService.csproj` (kept in sync with `snap/snapcraft.yaml`).
The Runtime NuGet version is that value. This repo does **not** cut GitHub Releases and does **not** own the bump decision.

**Ship a new version number:** the private M3U8-resolver release path patch-bumps LocalService (and related Client / plugin pins), commits those bumps so HEAD matches the artifacts, then consumes the published `VardyParty.LocalService.Runtime.<rid>` packages. Do not bump `<Version>` in ordinary product PRs on this repo just to republish packages. A hand bump here is allowed only to republish the host when an M3U8-resolver release needs a version tag that is already taken or has no Runtime package; `packaging/RUNTIME_CHANGELOG.md` records which versions were bumped that way, and M3U8-resolver's next patch bump starts from the `<Version>` in `VardyParty.LocalService.csproj`. 1.1.34 is such a hand bump: it publishes the Mullvad VPN host (see `packaging/RUNTIME_CHANGELOG.md`), which 1.1.33 does not contain. 1.2.0 is another: the next release has to be higher than the 1.1.48 already installed. 1.2.1 is another: it publishes the plugin bridge fix for compiler-generated async iterators. 1.2.2 is another: it republishes the Linux Runtime packages with the Playwright driver that 1.2.1 left out, and it ships the VPN fail-closed rule (`/v2` and `/play` for a Client that wants VPN go through the exit or get a 503, never direct). 1.3.0 is another: it releases the host changes made since 1.2.2. 1.3.1 is another: it releases the host changes made since 1.3.0, which no package holds because 1.3.0 was already published, and M3U8-resolver's next patch bump starts from 1.3.1. 1.3.2 is another: it releases the exit check changes made since 1.3.1, which was already published, and M3U8-resolver's next patch bump starts from 1.3.2.

When a bumped `<Version>` lands on `main`, CI runs and **Publish runtime NuGets** pushes the new host packages (`--skip-duplicate`, so an unchanged version will not overwrite an existing feed entry).

> **Caution:** Do not put the bracketed skip-ci token in PR titles, PR bodies, or squash/merge commit messages. If that token appears in any commit message on a push, GitHub skips **all** Actions for the push.


`VardyParty.LocalService.Client` keeps its own NuGet version and publishes separately when Client files change on `main` (see CI). It is not coupled to LocalService release numbering. CI pushes with `--skip-duplicate`, so **bump `<Version>` in `VardyParty.LocalService.Client.csproj` whenever the package contents change** (including its target frameworks); otherwise the push is silently skipped and the feed keeps the old build. 0.5.3 targets `net11.0` and `netstandard2.1`. The public local-service repository does not push that package; the workflow only pushes when it runs as `Vardy-Party/M3U8-resolver`.

**One-time setup**

- **Publish runtime NuGets** uses `permissions.packages: write` so `GITHUB_TOKEN` can push `VardyParty.LocalService.Runtime.<rid>`. The host project does not restore plugins, so that job does not need a `read:packages` token for host `PackageReference`s. Plugin assemblies are copied beside the host later and are not included in the published nupkg.
- Workflow `permissions.packages: write` on **Publish runtime NuGets** so `GITHUB_TOKEN` can push the host packages. This repo does not create tags or GitHub Releases.

## Open PRs follow main

`.github/workflows/update-open-prs-from-main.yml` (logic in `.github/scripts/update-open-prs-from-main.sh`, tests in `.github/scripts/`, run by the Script tests check) merges `main` into every open, non-draft,
same-repo PR branch that is behind, after every push to `main` (merge commit; never a rebase,
never a force-push), so nobody clicks "Update branch" (`main` requires branches to be up to
date before merging). It then dispatches `ci.yml` on each updated branch: pushes made with
`GITHUB_TOKEN` start no workflows, but `workflow_dispatch` is allowed, so the new head gets
the required checks without a PAT (the dispatched run reports the same check names as the
PR run). Drafts, forks, bot PRs (type Bot, `bot/*`),
up-to-date PRs and PRs that conflict with `main` are skipped and listed in the run summary;
the run does not fail. A conflicting PR needs a session to merge `origin/main` by hand. A
push refused because the branch moved meanwhile is retried once (re-fetch, merge again), never forced, and listed if it is refused again; the next run catches up, or
merge `origin/main` yourself. Limits: a merge to `main` made with `GITHUB_TOKEN` starts no
workflow, and a PR opened or taken out of draft while behind waits for the next push to
`main`; run the workflow by hand (Actions > Update open PRs from main > Run workflow) to
catch up. The merge push dismisses stale approvals exactly as "Update branch" does. Each
updated PR costs one dispatched CI run (Linux amd64 and arm64, Windows, macOS) per merge.

The macOS build is informational and lives in `.github/workflows/macos.yml`: if no runner has taken it within a minute, that
workflow cancels itself (local-service #72). A build that has started runs to the end; fork and bot runs cannot cancel and just wait.

Known caveat (seen on Client, which uses the same mechanism): a push made with `GITHUB_TOKEN` still
creates a `pull_request` run for the new head, held as `action_required` (approval for a bot
actor), and the dispatched `workflow_dispatch` run may not show its checks on the PR. If the
required checks do not appear on an updated PR, approve the held run or push an empty commit
from a session (the old manual way).
