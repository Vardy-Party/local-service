# VardyParty Local Service

Public host source for **Runtime NuGet** packages. This repo is not an end-user install path — do not install the service from here for production. Installer releases (MSIX, snap, GitHub Release) are cut from the private [M3U8-resolver](https://github.com/Vardy-Party/M3U8-resolver) pipeline using these packages plus plugins.

**Local development:** [DEVELOPMENT.md](./DEVELOPMENT.md).  
**Build installers locally (build-only: never publishes or pushes packages; Windows or Linux/WSL, with a sibling `Strategies` checkout):** [DEVELOPMENT.md](./DEVELOPMENT.md#local-build-of-the-installers-scriptsbuild-local-releaseps1).  
**V2 protocol / Chrome:** [docs/V2_CHROME.md](docs/V2_CHROME.md), [docs/V2_PROTOCOL.md](docs/V2_PROTOCOL.md).  
**Related packaging docs:** [docs/BOOTSTRAPPER.md](docs/BOOTSTRAPPER.md), [docs/INSTALLER_CHANNELS.md](docs/INSTALLER_CHANNELS.md).

## Packages

After CI succeeds on `main`, **Publish runtime NuGets** pushes:

`VardyParty.LocalService.Runtime.<rid>` → GitHub Packages (`win-x64`, `linux-x64`, `linux-arm64`)

Each package is a self-contained host for one RID. Plugin assemblies are **not** included.

`osx-x64` is **no longer published** (the last `Runtime.osx-x64` package is 1.1.32). Vardy Party does not ship on macOS, so there is no macOS installer. CI still builds and tests the host on macOS, reported through the `macOS build gate` job in `ci.yml` (informational only: a macOS failure is a warning and never blocks a PR), but that build is not packaged or published.

## Consume into an installer (MSIX / snap / etc.)

1. Authenticate to `https://nuget.pkg.github.com/Vardy-Party/index.json` with a token that has `read:packages`.
2. Download `VardyParty.LocalService.Runtime.<rid>` at the host version you want to ship.
3. Expand the nupkg and use `tools/publish/` as the self-contained publish directory.
4. Overlay plugin DLLs from the plugin packages on the same feed (pins live in M3U8-resolver `packaging/strategy-plugins.json`).
5. Feed that directory into your installer builder:
   - **Windows:** MSIX from the win-x64 tree
   - **Linux:** snap from the linux RID tree (`snap/snapcraft.yaml` in this repo is the template for `scripts/build-local-release.ps1`; M3U8-resolver builds from its own copy, so changes here must be synced there — see [DEVELOPMENT.md](DEVELOPMENT.md#snap-env-classic))

Private M3U8-resolver does this with `scripts/install-published-runtime.ps1` and the `release-from-public-runtime` workflow. Do not treat `dotnet add package` as the product install path — these packages are packaging inputs only.

## Changelog

See [packaging/RUNTIME_CHANGELOG.md](packaging/RUNTIME_CHANGELOG.md) (also embedded in each Runtime nupkg README).
