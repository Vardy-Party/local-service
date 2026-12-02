# Installer channels (what the website serves)

Three channels can disagree. After a release, they must not.

| Channel | What it serves | Authoritative for |
| --- | --- | --- |
| **GitHub Releases (`Vardy-Party/Client`)** | Windows MSIX, Android APK, `vardyparty.cer` | Client installers. The site reads `/releases/latest` (with R2 `client-release-latest.json` as a rate-limit fallback). |
| **GitHub Releases (`Vardy-Party/M3U8-resolver`)** | LocalService Windows MSIX (+ optional snap) | Helper installers mirrored for humans; the **site** does **not** pull helpers from here. |
| **R2 (`vardyparty-installers`)** | Stable keys: `VardyParty.LocalService-win-x64.msix`, linux snaps, `client-release-latest.json` | Website helper downloads (`/downloads/helper-*`). Client snapshot JSON only. |
| **Local source / `dotnet` / `package-android.ps1`** | Whatever is on disk | Dev only. Not what the website serves until the M3U8-resolver release publishes it. |

## Local build (`scripts/build-local-release.ps1`)

This script is **build-only**. It builds installers on a developer machine so they can be installed and tested, and it publishes nothing: no R2 upload, no GitHub Release, no NuGet push to GitHub Packages, no workflow dispatch. The channels in the table above are fed by the M3U8-resolver release (from the published Runtime and Strategies packages) and by Client CD, not by this script. The earlier `-PublishOnly`, `-AllowDirtyPublish`, `-SkipPublish` and `-SkipNugetPublish` switches and the `gh release create` / R2 / `dotnet nuget push` steps no longer exist.

What a developer gets: a LocalService MSIX (Windows) and a snap (Linux, host architecture) that carry the Strategies plugin DLLs built from a sibling `Strategies` checkout, so the installed local-service runs the Strategies binaries just built. On Linux and WSL a bare `pwsh ./scripts/build-local-release.ps1` is enough; the Windows-only work is skipped. Prerequisites and the Linux / WSL steps (pwsh, .NET 11, snapcraft, the sibling checkout, Auth0 values) are in [DEVELOPMENT.md](../DEVELOPMENT.md#local-build-of-the-installers-scriptsbuild-local-releaseps1). How the Strategies side is built and consumed is documented in the Strategies repo ([AGENTS.md](https://github.com/Vardy-Party/Strategies/blob/main/AGENTS.md)); it is keeping the Strategies build out of here so this repo only carries its own.

Outputs go to `artifacts/local-release/<timestamp>/`. The script also writes `provenance.json` there: commit SHAs, the Strategies plugin versions shipped, and SHA-256 of each artifact. It is a **local build record** for the person who ran the build. Nothing uploads or consumes it.

To ship to users, commit the version bumps (LocalService `Version`), let CI publish the Runtime and Strategies packages, update `packaging/strategy-plugins.json` to the published plugin versions, then run the M3U8-resolver release.

## Checking what a visitor installs

1. Site Client APK/MSIX URL → should match `gh release view --repo Vardy-Party/Client` latest asset digest.
2. Site helper → R2 object behind `/downloads/helper-windows` (Auth0 session required); size/hash should match the M3U8-resolver release asset for that LocalService version.
3. Installed LocalService `/health` `version` should match the LocalService version in the M3U8-resolver release. The Strategies plugin versions that release shipped are in `packaging/strategy-plugins.json` on the tagged commit.
