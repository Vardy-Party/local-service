## Changelog

Version numbers are cut by the private M3U8-resolver release (it bumps `<Version>` here when shipping). Do not bump host version in product PRs on this repo. The exceptions are 1.1.32, bumped by hand in this repo to publish all four RIDs for the first time, and 1.1.33, bumped by hand in this repo to republish the same host for the M3U8-resolver release that needs new plugin pins; M3U8-resolver's next patch bump starts from 1.1.33. Releases after 1.1.32 no longer publish `osx-x64` (the last `Runtime.osx-x64` package is 1.1.32): Vardy Party does not ship on macOS, and CI still builds macOS and reports through the macOS build gate. Runtime packages are `win-x64`, `linux-x64` and `linux-arm64`.

- **1.1.33** — Republish of the 1.1.32 host (no host code changes) for `win-x64`, `linux-x64` and `linux-arm64` only; `osx-x64` is no longer published. Plugin pins moved to Abstractions 0.2.9, V1 0.1.7, V2 0.1.9, V1.Scrape 0.1.21, V2.Scrape 0.1.30, the first Strategies packages that implement the `LocalServicePluginEntry` registration contract. Runtime packages exclude plugins; the combined installer with working `/play` and `/v2` is the M3U8-resolver release.
- **1.1.32** — First release published for all four RIDs (`win-x64`, `linux-x64`, `linux-arm64`, `osx-x64`); 1.1.31 was `win-x64` only.
- **1.1.32** — Package README: consume-into-installer guidance + changelog (no service install steps).
- **1.1.32** — New `Playwright:InstallBrowserOnStartup` setting (default `true`); set `false` to skip the first-run Chromium install.
- **1.1.31** — Public `win-x64` Runtime package published via CI.
- **1.1.30** — First `Runtime.<rid>` host packages (plugins excluded).
