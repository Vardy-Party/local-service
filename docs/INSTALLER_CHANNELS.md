# Installer channels (what the website serves)

Three channels can disagree. After a release, they must not.

| Channel | What it serves | Authoritative for |
| --- | --- | --- |
| **GitHub Releases (`Vardy-Party/Client`)** | Windows MSIX, Android APK, `vardyparty.cer` | Client installers. The site reads `/releases/latest` (with R2 `client-release-latest.json` as a rate-limit fallback). |
| **GitHub Releases (`Vardy-Party/M3U8-resolver`)** | LocalService Windows MSIX (+ optional snap) | Helper installers mirrored for humans; the **site** does **not** pull helpers from here. |
| **R2 (`vardyparty-installers`)** | Stable keys: `VardyParty.LocalService-win-x64.msix`, linux snaps, `client-release-latest.json` | Website helper downloads (`/downloads/helper-*`). Client snapshot JSON only. |
| **Local source / `dotnet` / `package-android.ps1`** | Whatever is on disk | Dev only. Not what the website serves until the M3U8-resolver release publishes it. |

## Local build (`scripts/build-local-release.ps1`)

This script is **build-only**. It builds installers on a developer machine so they can be installed and tested, and it publishes nothing: no R2 upload, no GitHub Release, no NuGet push to GitHub Packages, no workflow dispatch. The channels in the table above are fed by the M3U8-resolver release (from the published Runtime and plugin packages) and by Client CD, not by this script. The earlier `-PublishOnly`, `-AllowDirtyPublish`, `-SkipPublish` and `-SkipNugetPublish` switches and the `gh release create` / R2 / `dotnet nuget push` steps no longer exist.

What a developer gets: a LocalService MSIX (Windows) and a snap (Linux, host architecture) that carry the plugin DLLs built from a sibling `Strategies` checkout, so the installed local-service runs the plugin binaries just built. On Linux and WSL a bare `pwsh ./scripts/build-local-release.ps1` is enough; the Windows-only work is skipped. Prerequisites and the Linux / WSL steps (pwsh, .NET 11, snapcraft, the sibling checkout, Auth0 values) are in [DEVELOPMENT.md](../DEVELOPMENT.md#local-build-of-the-installers-scriptsbuild-local-releaseps1). How the plugins are built and consumed is documented in the Strategies repo ([AGENTS.md](https://github.com/Vardy-Party/Strategies/blob/main/AGENTS.md)); this repo does not duplicate it.

Outputs go to `artifacts/local-release/<timestamp>/`. The script also writes `provenance.json` there: commit SHAs, the plugin versions shipped, and SHA-256 of each artifact. It is a **local build record** for the person who ran the build. Nothing uploads or consumes it.

To ship to users, commit the version bumps (LocalService `Version`), let CI publish the Runtime and plugin packages, update `packaging/plugins.json` to the published plugin versions, then run the M3U8-resolver release.

## Checking what a visitor installs

1. Site Client APK/MSIX URL → should match `gh release view --repo Vardy-Party/Client` latest asset digest.
2. Site helper → R2 object behind `/downloads/helper-windows` (Auth0 session required); size/hash should match the M3U8-resolver release asset for that LocalService version.
3. Installed LocalService `/health` `version` should match the LocalService version in the M3U8-resolver release. The plugin versions that release shipped are in `packaging/plugins.json` on the tagged commit.

## Which account the Linux snap service runs as

**The dedicated `vardyparty` system account**, the same one `local-scripts/install-service-linux.sh` and the macOS installer use (local-service #62).

snapd starts a classic daemon as root and has no setting for an account of our own, so the service itself does the change before it opens any file or socket (`SnapServiceAccount`): it creates `vardyparty` if missing, hands it `/var/lib/vardyparty-local-service`, `/var/lib/vardyparty-local-service-key` (both `0700`) and its data under `$SNAP_COMMON`, then re-executes itself as that account through `setpriv`. Every start does this, so an upgrade from a root-running snap needs no manual step: the host share, Data Protection keys and TLS certificate that Clients pin are copied across once. If any step fails the service exits; it never carries on as root.

**Trade-off.** Running the daemon as root and letting the profile be sealed to root was smaller, but it would leave a LAN-facing service, and the unsandboxed Chromium that loads third-party pages, running as root. The cost of the dedicated account is that the start runs a few provisioning commands as root, and that `snap remove` leaves the `vardyparty` account and the `/var/lib/vardyparty-local-service*` directories behind.
