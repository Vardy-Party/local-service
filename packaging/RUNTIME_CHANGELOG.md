## Changelog

Version numbers are cut by the private M3U8-resolver release (it bumps `<Version>` here when shipping). Do not bump host version in product PRs on this repo.

- **Unreleased** — Package README: consume-into-installer guidance + changelog (no service install steps).
- **Unreleased** — New `Playwright:InstallBrowserOnStartup` setting (default `true`); set `false` to skip the first-run Chromium install (used by the snap).
- **1.1.31** — Public `win-x64` Runtime package published via CI.
- **1.1.30** — First `Runtime.<rid>` host packages (strategy plugins excluded).
