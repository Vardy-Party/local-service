#Requires -Version 7.0
<#
.SYNOPSIS
  Local build of the LocalService installers: Windows MSIX and a Linux snap for the
  host architecture, plus (Windows only) the Client Windows MSIX and Android APK.
  Build-only: nothing is published.

.DESCRIPTION
  Run it from a ``local-service`` checkout that sits next to a ``Strategies`` checkout
  (the directory must be named exactly ``Strategies``; Linux file systems are case
  sensitive). The script packs Strategies from that checkout into ``local-nuget/`` and
  overlays those local plugin DLLs onto the published host, so what you install is the
  host from this checkout plus the Strategies binaries you just built.

    1. Fail-fast preflight (Auth0, snapcraft; on Windows also the PFX and Windows SDK)
    2. Patch-bump LocalService Version (+ Client ApplicationDisplayVersion on Windows)
    3. Pack the Strategies plugins named in ``packaging/strategy-plugins.json`` into
       ``local-nuget/``. With ``-PushNuget`` (Windows default; see that parameter) the
       Strategies versions are patch-bumped first and the packs are pushed to GitHub
       Packages, which needs a PAT with ``write:packages``.
    4. Build installers with Auth0/appsettings injected; the plugin DLLs are copied
       next to the host in the win-x64 layout and in the snap payload.
    5. Write provenance.json (repo SHAs, plugin versions, artifact hashes) next to the
       artifacts. It is a local build record only; nothing consumes it automatically.

  Platforms: on Windows the script builds the Windows MSIX, the Client MSIX/APK and
  an arm64 snap through WSL. On Linux (including WSL) a bare run builds the native
  snap for the host architecture (linux-x64 on x86_64, linux-arm64 on aarch64) and
  skips all Windows work, including the Client MSIX and Android APK.

  This script is build-only: it never uploads to R2 or GitHub Releases. Public
  installer publishing lives in the M3U8-resolver release from the published
  Runtime + Strategies packages.

  The Version bumps are left dirty for review; commit them before the M3U8-resolver
  release so the tag points at the same versions.

.PARAMETER PushNuget
  Push the packed Strategies packages to GitHub Packages (same feed CI uses) after
  patch-bumping their Versions. Needs a PAT with ``write:packages``. Off by default on
  Linux, so a bare run never needs a write PAT. On Windows the existing behaviour is
  kept: pushing is the default and ``-SkipNugetPublish`` turns it off. After a push,
  update ``packaging/strategy-plugins.json`` to the pushed versions yourself.

.PARAMETER SkipNugetPublish
  Windows only: do not push, pack into local-nuget only. Rejected with -PushNuget.

.PARAMETER SkipSnap
  Skip the Linux snap (WSL/snapcraft on Windows, snapcraft directly on Linux).
  Alias: -SkipPi.

.PARAMETER SkipLocalServiceWindows
  Skip rebuilding the LocalService Windows MSIX; reuse the newest matching
  ``artifacts/local-release/**/VardyParty.LocalService-win-x64-<version>.msix``
  (use after a successful Win MSIX when retrying the snap / Client). Only meaningful
  on Windows.

.PARAMETER SkipAndroid
  Skip Android APK. Always skipped on Linux.

.PARAMETER SkipClient
  Skip Client Windows MSIX + Android. Forced on Linux (``-SkipClient:`$false`` is
  ignored there with a notice).

.PARAMETER SkipLocalService
  Skip the LocalService installers (Windows MSIX and Linux snap).

.EXAMPLE
  # Linux / WSL: native snap for the host arch, no flags needed
  pwsh ./scripts/build-local-release.ps1

.EXAMPLE
  # Windows: all installers, Strategies packed from ../Strategies
  pwsh ./scripts/build-local-release.ps1

.EXAMPLE
  # Resume after the Windows MSIX already succeeded (retry snap -> Client)
  pwsh ./scripts/build-local-release.ps1 -SkipVersionBump -SkipStrategiesPack -SkipLocalServiceWindows
#>
[CmdletBinding()]
param(
    [string]$ClientRepo = '',
    [string]$StrategiesRepo = '',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$SkipClient,
    [switch]$SkipLocalService,
    [switch]$SkipLocalServiceWindows,
    [switch]$SkipStrategiesPack,
    [switch]$SkipVersionBump,
    [Alias('SkipPi')]
    [switch]$SkipSnap,
    [switch]$SkipAndroid,
    [switch]$PushNuget,
    [switch]$SkipNugetPublish,
    [string]$PfxPath = '',
    [string]$PfxPassword = '',
    [ValidateSet('local', 'preview', 'production')]
    [string]$AndroidApi = 'production'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..')
Set-Location $repoRoot

# Same script on Windows, WSL, and native Linux: pwsh 7 runs everywhere.
# Windows builds MSIX + an arm64 snap via WSL; Linux builds the host-arch snap natively.
$IsWindowsHost = $IsWindows
$IsLinuxHost = $IsLinux

if ($PushNuget -and $SkipNugetPublish) {
    throw '-PushNuget and -SkipNugetPublish contradict each other. Pass only one.'
}

if ($IsLinuxHost) {
    # The Client MSIX/APK cannot be built here, so skip them and let a bare
    # `pwsh ./scripts/build-local-release.ps1` just build the Linux snap. The Windows
    # MSIX needs no flag: its branches are already gated on $IsWindowsHost.
    $SkipClient = $true
    Write-Host 'Linux host: skipping Client MSIX/APK and LocalService Windows MSIX (building the native snap only).' -ForegroundColor Yellow
}

# Pushing Strategies packs to the shared feed needs a write:packages PAT and leaves
# Strategies Version bumps dirty. Opt-in everywhere except Windows, which keeps its
# existing behaviour (push unless -SkipNugetPublish).
$pushStrategiesNuget = $PushNuget -or ($IsWindowsHost -and -not $SkipNugetPublish)
if ($SkipLocalService -or $SkipStrategiesPack) { $pushStrategiesNuget = $false }

# One row per snap target. Windows cross-builds arm64 through WSL; Linux builds
# the host arch. The checked-in snap/snapcraft.yaml is the amd64 template, so the
# arm64 row carries the values that replace the template's (multiarch triplet,
# Playwright host platform).
$snapTargets = @{
    amd64 = @{ Rid = 'linux-x64';   SnapArch = 'amd64'; PlaywrightPlatform = 'ubuntu22.04-x64';   Multiarch = 'x86_64-linux-gnu' }
    arm64 = @{ Rid = 'linux-arm64'; SnapArch = 'arm64'; PlaywrightPlatform = 'ubuntu22.04-arm64'; Multiarch = 'aarch64-linux-gnu' }
}

function Get-DotEnvValue([string]$envFile, [string]$key) {
    if (-not (Test-Path -LiteralPath $envFile)) { return $null }
    foreach ($line in Get-Content -LiteralPath $envFile) {
        $trim = $line.Trim()
        if ($trim.StartsWith('#') -or $trim.Length -eq 0) { continue }
        $eq = $trim.IndexOf('=')
        if ($eq -lt 1) { continue }
        if ($trim.Substring(0, $eq).Trim() -ne $key) { continue }
        return $trim.Substring($eq + 1).Trim().Trim('"').Trim("'")
    }
    return $null
}

function Resolve-SiblingRepo([string]$explicit, [string[]]$candidates) {
    if (-not [string]::IsNullOrWhiteSpace($explicit)) {
        return (Resolve-Path -LiteralPath $explicit -ErrorAction Stop).Path
    }
    $parent = Split-Path $repoRoot -Parent
    foreach ($name in $candidates) {
        $try = Join-Path $parent $name
        if (Test-Path -LiteralPath $try) { return (Resolve-Path -LiteralPath $try).Path }
    }
    throw "Could not find sibling repo among: $($candidates -join ', '). Pass an explicit path."
}

# The host does not PackageReference the Strategies plugins. The plugin ids come from
# packaging/strategy-plugins.json, the same manifest scripts/install-published-runtime.ps1
# reads, and their lib DLLs are copied next to the published host.
$pluginManifestPath = Join-Path $repoRoot 'packaging/strategy-plugins.json'

# RuntimeNuget.ps1 turns on strict mode for the scope it is dot-sourced into. This
# script is not strict-mode clean, so switch it back off after loading the helpers
# (Get-NupkgLibAssemblyNames, Add-PluginAssemblies, Save-GitHubNuGetPackage).
. (Join-Path $repoRoot '.github/scripts/RuntimeNuget.ps1')
Set-StrictMode -Off

function Get-StrategyPluginManifest {
    $plugins = @(Get-Content -LiteralPath $pluginManifestPath -Raw | ConvertFrom-Json)
    if ($plugins.Count -eq 0) { throw "No strategy plugins listed in $pluginManifestPath." }
    return $plugins
}

function Find-PriorLocalNupkg([string]$packageId) {
    # Newest <id>.<version>.nupkg already in local-nuget (a previous run), by version.
    if (-not (Test-Path -LiteralPath $localNuget)) { return $null }
    # "V1.<ver>.nupkg" must not match "V1.Scrape.<ver>.nupkg", so the part after the id
    # has to start with a digit.
    $candidates = foreach ($file in Get-ChildItem -LiteralPath $localNuget -Filter "$packageId.*.nupkg" -File) {
        $version = $file.Name.Substring($packageId.Length + 1, $file.Name.Length - $packageId.Length - 1 - '.nupkg'.Length)
        $core = ($version -split '[-+]')[0]
        $parsed = $null
        if ($version -match '^\d' -and [version]::TryParse($core, [ref]$parsed)) {
            [pscustomobject]@{ File = $file; Sort = $parsed }
        }
    }
    return @($candidates | Sort-Object Sort -Descending | Select-Object -First 1 -ExpandProperty File)[0]
}

function Add-LocalStrategyPlugins {
    <#
      Copies the plugin lib DLLs next to a freshly published host. Source per plugin:
        1. the pack built from the sibling Strategies checkout in this run
        2. with -SkipStrategiesPack, the newest earlier pack in local-nuget
        3. otherwise the manifest version from the GitHub Packages feed
           (needs NUGET_GITHUB_TOKEN with read:packages)
      Returns the "id version (source)" lines that were shipped.
    #>
    param([Parameter(Mandatory)][string]$PublishDir)

    $shipped = [System.Collections.Generic.List[string]]::new()
    $scratch = Join-Path ([IO.Path]::GetTempPath()) ("vp-plugins-" + [guid]::NewGuid().ToString('n'))
    try {
        foreach ($plugin in Get-StrategyPluginManifest) {
            $nupkg = $null
            $source = $null
            $version = $plugin.version
            if ($builtStrategyNupkgs.ContainsKey($plugin.id)) {
                $nupkg = $builtStrategyNupkgs[$plugin.id]
                $version = $publishedStrategyVersions[$plugin.id]
                $source = 'built from Strategies checkout'
            }
            elseif ($SkipStrategiesPack -and ($prior = Find-PriorLocalNupkg $plugin.id)) {
                $nupkg = $prior.FullName
                $version = $prior.BaseName.Substring($plugin.id.Length + 1)
                $source = 'prior local-nuget pack'
            }
            else {
                $token = $env:NUGET_GITHUB_TOKEN
                if ([string]::IsNullOrWhiteSpace($token)) { $token = Get-DotEnvValue $envFile 'NUGET_GITHUB_TOKEN' }
                if ([string]::IsNullOrWhiteSpace($token)) {
                    throw "No local pack for $($plugin.id) and no NUGET_GITHUB_TOKEN (read:packages) to fetch $($plugin.version) from the feed. Run without -SkipStrategiesPack so it is packed from the Strategies checkout."
                }
                $nupkg = Join-Path $scratch "$($plugin.id).$($plugin.version).nupkg"
                Save-GitHubNuGetPackage -Id $plugin.id -Version $plugin.version -OutFile $nupkg -Token $token
                $source = 'GitHub Packages feed'
            }
            $names = @(Get-NupkgLibAssemblyNames -Nupkg $nupkg)
            if ($names.Count -eq 0) { throw "No lib assemblies in $($plugin.id) ($nupkg)." }
            Add-PluginAssemblies -PublishDir $PublishDir -PluginNupkg $nupkg -AssemblyNames $names
            $line = "$($plugin.id) $version ($source)"
            $shipped.Add($line)
            Write-Host "  plugin $line -> $($names -join ', ')" -ForegroundColor DarkGray
        }
    }
    finally {
        Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
    }
    return @($shipped)
}

function Test-GithubPackagesWriteToken([string]$token) {
    <#
      Returns @{ Ok=bool; Login=string; Scopes=string; Reason=string }
      Classic PATs must include write:packages. Fine-grained (empty X-OAuth-Scopes)
      are accepted only when /user succeeds — Packages: Write must be granted on the org.
    #>
    $result = [ordered]@{ Ok = $false; Login = $null; Scopes = $null; Reason = 'empty token' }
    if ([string]::IsNullOrWhiteSpace($token)) { return [pscustomobject]$result }
    try {
        $resp = Invoke-WebRequest -Uri 'https://api.github.com/user' -Headers @{
            Authorization = "Bearer $token"
            'User-Agent'  = 'vardyparty-local-release'
            Accept        = 'application/vnd.github+json'
        } -UseBasicParsing
    }
    catch {
        $code = $null
        if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
        $result.Reason = if ($code -eq 401) { 'token invalid or expired (GitHub 401)' } else { "GitHub /user failed: $($_.Exception.Message)" }
        return [pscustomobject]$result
    }
    $login = ($resp.Content | ConvertFrom-Json).login
    $scopesRaw = $resp.Headers['X-OAuth-Scopes']
    if ($scopesRaw -is [array]) { $scopesRaw = ($scopesRaw -join ', ') }
    $scopes = [string]$scopesRaw
    $result.Login = $login
    $result.Scopes = $scopes
    if ([string]::IsNullOrWhiteSpace($scopes)) {
        # Fine-grained PAT — scope header empty; caller must have Packages Write on Vardy-Party.
        $result.Ok = $true
        $result.Reason = "fine-grained as $login (ensure Packages: Write on Vardy-Party)"
        return [pscustomobject]$result
    }
    if ($scopes -match '(?i)(^|,\s*)write:packages(\s*,|$)') {
        $result.Ok = $true
        $result.Reason = "classic PAT as $login with write:packages"
        return [pscustomobject]$result
    }
    $result.Reason = "classic PAT as $login lacks write:packages (scopes: $scopes). Create a PAT with write:packages and authorize SSO for Vardy-Party."
    return [pscustomobject]$result
}

function Set-DotEnvValue([string]$envFile, [string]$key, [string]$value) {
    $lines = @()
    $found = $false
    if (Test-Path -LiteralPath $envFile) {
        foreach ($line in Get-Content -LiteralPath $envFile) {
            if ($line -match "^\s*$([regex]::Escape($key))\s*=") {
                $lines += "$key=$value"
                $found = $true
            }
            else { $lines += $line }
        }
    }
    if (-not $found) { $lines += "$key=$value" }
    $dir = Split-Path $envFile -Parent
    if ($dir -and -not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Path $dir | Out-Null }
    Set-Content -LiteralPath $envFile -Value $lines -Encoding utf8
}

function Get-NugetPushApiKey([string]$envFile) {
    $candidates = [System.Collections.Generic.List[object]]::new()
    if (-not [string]::IsNullOrWhiteSpace($env:NUGET_GITHUB_TOKEN)) {
        $candidates.Add([pscustomobject]@{ Source = 'env:NUGET_GITHUB_TOKEN'; Token = $env:NUGET_GITHUB_TOKEN.Trim() })
    }
    $fromFile = Get-DotEnvValue $envFile 'NUGET_GITHUB_TOKEN'
    if (-not [string]::IsNullOrWhiteSpace($fromFile)) {
        $candidates.Add([pscustomobject]@{ Source = '.env NUGET_GITHUB_TOKEN'; Token = $fromFile.Trim() })
    }
    try {
        $gh = (gh auth token --user Vardy-Party).Trim()
        if ($gh) { $candidates.Add([pscustomobject]@{ Source = 'gh auth Vardy-Party'; Token = $gh }) }
    }
    catch { }

    $lastReason = 'no NUGET_GITHUB_TOKEN candidates'
    foreach ($c in $candidates) {
        $probe = Test-GithubPackagesWriteToken $c.Token
        if ($probe.Ok) {
            Write-Host "  NuGet push auth: $($c.Source) — $($probe.Reason)" -ForegroundColor DarkGray
            return $c.Token
        }
        $lastReason = "$($c.Source): $($probe.Reason)"
        Write-Host "  skip $($c.Source): $($probe.Reason)" -ForegroundColor DarkYellow
    }
    throw "Need a GitHub PAT with write:packages (SSO for Vardy-Party). $lastReason"
}

function Find-SdkTool([string]$exeName) {
    $tool = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter $exeName -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match "\\x64\\$([regex]::Escape($exeName))$" } |
        Sort-Object FullName -Descending |
        Select-Object -First 1
    if (-not $tool) { throw "$exeName not found under Windows Kits. Install the Windows SDK." }
    return $tool.FullName
}

function Step-PatchSemVer([string]$version) {
    $core = ($version -split '[-+]')[0].Trim()
    $parts = $core.Split('.')
    if ($parts.Count -lt 2) { throw "Expected MAJOR.MINOR.PATCH (got '$version')" }
    [int]$major = $parts[0]
    [int]$minor = $parts[1]
    [int]$patch = if ($parts.Count -ge 3) { $parts[2] } else { 0 }
    $patch++
    return "$major.$minor.$patch"
}

function Set-CsprojVersion([string]$csprojPath, [string]$newVersion) {
    $text = [IO.File]::ReadAllText($csprojPath)
    if ($text -notmatch '<Version>[^<]+</Version>') { throw "No <Version> in $csprojPath" }
    $updated = [regex]::Replace($text, '<Version>[^<]+</Version>', "<Version>$newVersion</Version>", 1)
    [IO.File]::WriteAllText($csprojPath, $updated)
}

function Set-ApplicationDisplayVersion([string]$versionPropsPath, [string]$newDisplay) {
    $text = [IO.File]::ReadAllText($versionPropsPath)
    if ($text -notmatch '<ApplicationDisplayVersion>[^<]+</ApplicationDisplayVersion>') {
        throw "No <ApplicationDisplayVersion> in $versionPropsPath"
    }
    $updated = [regex]::Replace(
        $text,
        '<ApplicationDisplayVersion>[^<]+</ApplicationDisplayVersion>',
        "<ApplicationDisplayVersion>$newDisplay</ApplicationDisplayVersion>",
        1)
    [IO.File]::WriteAllText($versionPropsPath, $updated)
}

function Get-CsprojVersion([string]$csprojPath) {
    [xml]$proj = Get-Content -LiteralPath $csprojPath
    $v = @($proj.Project.PropertyGroup.Version) | Where-Object { $_ } | Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($v)) { throw "No <Version> in $csprojPath" }
    return [string]$v
}

function Get-GitHeadSha([string]$repoPath) {
    $sha = (& git -C $repoPath rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($sha)) {
        return $null
    }
    return $sha.Trim()
}

function Get-GitShortSha([string]$repoPath) {
    $sha = Get-GitHeadSha $repoPath
    if (-not $sha) { return 'unknown' }
    return $sha.Substring(0, [Math]::Min(12, $sha.Length))
}

function Test-GitPathDirty([string]$repoPath, [string[]]$relativePaths) {
    $dirty = [System.Collections.Generic.List[string]]::new()
    foreach ($rel in $relativePaths) {
        if ([string]::IsNullOrWhiteSpace($rel)) { continue }
        $full = Join-Path $repoPath $rel
        if (-not (Test-Path -LiteralPath $full)) { continue }
        $status = (& git -C $repoPath status --porcelain -- $rel 2>$null)
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($status)) {
            $dirty.Add($rel)
        }
    }
    return @($dirty)
}

function Get-FileSha256([string]$path) {
    if (-not $path -or -not (Test-Path -LiteralPath $path)) { return $null }
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Write-ReleaseProvenance {
    param(
        [string]$OutDir,
        [hashtable]$Payload
    )
    $path = Join-Path $OutDir 'provenance.json'
    $Payload | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
    Write-Host "Wrote $path" -ForegroundColor Green
    return $path
}

function Get-ProvenancePublishProps([string]$version, [string]$commitSha) {
    if ([string]::IsNullOrWhiteSpace($commitSha)) {
        throw 'Cannot stamp InformationalVersion without a commit SHA (clean HEAD required for publish-quality builds).'
    }
    $info = "$version+$commitSha"
    return @(
        "/p:SourceRevisionId=$commitSha",
        "/p:InformationalVersion=$info"
    )
}

function ConvertTo-MsixFourPart([string]$semver) {
    $parts = (($semver -split '[-+]')[0]).Split('.')
    return '{0}.{1}.{2}.{3}' -f `
        $(if ($parts.Count -ge 1) { $parts[0] } else { 1 }),
        $(if ($parts.Count -ge 2) { $parts[1] } else { 0 }),
        $(if ($parts.Count -ge 3) { $parts[2] } else { 0 }),
        $(if ($parts.Count -ge 4) { $parts[3] } else { 0 })
}

function Import-Auth0EnvFromDotEnv([string]$envFile) {
    foreach ($key in @(
            'AUTH0_DOMAIN', 'AUTH0_AUDIENCE', 'AUTH0_CLAIM_NAMESPACE',
            'AUTH0_REQUIREDROLECLAIMTYPE', 'AUTH0_REQUIREDROLE', 'AUTH0_REQUIRED_PERMISSION',
            'SCRAPE_HEALTH_ALLOWED_API_HOSTS'
        )) {
        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($key))) {
            $fromEnv = Get-DotEnvValue $envFile $key
            if ($fromEnv) { Set-Item -Path "Env:$key" -Value $fromEnv }
        }
    }
}

function Invoke-WithAuth0InjectedAppsettings {
    param(
        [string]$AppsettingsPath,
        [scriptblock]$Action
    )
    # $env:TEMP is unset on Linux/WSL.
    $backup = Join-Path ([IO.Path]::GetTempPath()) ("vp-appsettings-{0}.json" -f [guid]::NewGuid().ToString('n'))
    Copy-Item -LiteralPath $AppsettingsPath -Destination $backup -Force
    try {
        & (Join-Path $PSScriptRoot 'merge-appsettings-auth0.ps1') -AppsettingsPath $AppsettingsPath
        & $Action
    }
    finally {
        Copy-Item -LiteralPath $backup -Destination $AppsettingsPath -Force
        Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
    }
}

# ── Fail-fast preflight (ask / load everything before any build) ────────────
$envFile = Join-Path $repoRoot '.env'
$preflightErrors = [System.Collections.Generic.List[string]]::new()
$pfx = $null

Write-Host "`n=== Preflight (fail-fast) ===" -ForegroundColor Cyan
Write-Host "Loading from $envFile when present; prompting only for missing secrets." -ForegroundColor DarkGray

function Require-Ok([bool]$ok, [string]$message) {
    if ($ok) { Write-Host "  OK  $message" -ForegroundColor Green }
    else {
        Write-Host "  FAIL  $message" -ForegroundColor Red
        $preflightErrors.Add($message)
    }
}

# Sibling repos (Client only matters for the Windows builds; on Linux it is
# auto-skipped, so a Linux-only checkout does not fail on a missing sibling)
if (-not $SkipClient) {
    try {
        $ClientRepo = Resolve-SiblingRepo $ClientRepo @('VardyParty-Client', 'Client')
        Require-Ok $true "Client repo: $ClientRepo"
    }
    catch {
        Require-Ok $false "Client repo: $($_.Exception.Message)"
    }
}

# Strategies is only needed to pack the plugins (skipped with -SkipStrategiesPack, which
# falls back to earlier local-nuget packs or the feed). The sibling directory must be
# named exactly "Strategies" (case-sensitive on Linux) unless -StrategiesRepo is given.
if (-not $SkipLocalService -and -not $SkipStrategiesPack) {
    try {
        $StrategiesRepo = Resolve-SiblingRepo $StrategiesRepo @('Strategies')
        Require-Ok $true "Strategies repo: $StrategiesRepo"
    }
    catch {
        Require-Ok $false "Strategies repo: $($_.Exception.Message)"
    }
}

# Record tip SHAs early (preflight) so provenance survives later bumps / builds.
$provenanceShas = [ordered]@{
    localservice = Get-GitHeadSha $repoRoot
    client       = if ($ClientRepo) { Get-GitHeadSha $ClientRepo } else { $null }
    strategies   = if ($StrategiesRepo) { Get-GitHeadSha $StrategiesRepo } else { $null }
}
Write-Host ("  SHAs  LS={0} Client={1} Strategies={2}" -f `
        (Get-GitShortSha $repoRoot), `
        $(if ($ClientRepo) { Get-GitShortSha $ClientRepo } else { 'n/a' }), `
        $(if ($StrategiesRepo) { Get-GitShortSha $StrategiesRepo } else { 'n/a' })) -ForegroundColor DarkGray

# PFX — Windows MSIX signing only; Linux runs skip it (no PFX file, no prompt)
$needsWindowsSigning = $IsWindowsHost -and ((-not $SkipLocalService -and -not $SkipLocalServiceWindows) -or (-not $SkipClient))
if ($needsWindowsSigning) {
    if ([string]::IsNullOrWhiteSpace($PfxPath)) {
        $PfxPath = Join-Path $ClientRepo 'certs\vardyparty.pfx'
    }
    Require-Ok (Test-Path -LiteralPath $PfxPath) "PFX file: $PfxPath"

    if ([string]::IsNullOrWhiteSpace($PfxPassword)) { $PfxPassword = $env:WINDOWS_CERT_PASSWORD }
    if ([string]::IsNullOrWhiteSpace($PfxPassword)) { $PfxPassword = $env:MSIX_CERT_PASSWORD }
    if ([string]::IsNullOrWhiteSpace($PfxPassword)) { $PfxPassword = Get-DotEnvValue $envFile 'WINDOWS_CERT_PASSWORD' }
    if ([string]::IsNullOrWhiteSpace($PfxPassword) -and (Test-Path -LiteralPath $PfxPath)) {
        Write-Host ''
        $secure = Read-Host -AsSecureString 'PFX password (WINDOWS_CERT_PASSWORD)'
        $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        $PfxPassword = [Runtime.InteropServices.Marshal]::PtrToStringAuto($bstr)
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
    }
    if ([string]::IsNullOrWhiteSpace($PfxPassword)) {
        Require-Ok $false 'PFX password missing (set WINDOWS_CERT_PASSWORD in .env or enter at prompt)'
    }
    else {
        try {
            $pfx = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($PfxPath, $PfxPassword)
            $env:MSIX_CERT_PASSWORD = $PfxPassword
            $env:WINDOWS_CERT_PASSWORD = $PfxPassword
            Require-Ok $true "PFX opens (thumbprint $($pfx.Thumbprint))"
        }
        catch {
            Require-Ok $false "PFX password rejected: $($_.Exception.Message)"
        }
    }
}

# LocalService Auth0 from .env
Import-Auth0EnvFromDotEnv $envFile
if (-not $SkipLocalService) {
    $domain = $env:AUTH0_DOMAIN
    $audience = $env:AUTH0_AUDIENCE
    if ([string]::IsNullOrWhiteSpace($domain)) {
        $domain = Read-Host 'AUTH0_DOMAIN (custom login host, e.g. auth.example.com)'
        if ($domain) { $env:AUTH0_DOMAIN = $domain.Trim() }
    }
    if ([string]::IsNullOrWhiteSpace($audience)) {
        $audience = Read-Host 'AUTH0_AUDIENCE'
        if ($audience) { $env:AUTH0_AUDIENCE = $audience.Trim() }
    }
    Require-Ok (-not [string]::IsNullOrWhiteSpace($env:AUTH0_DOMAIN)) "AUTH0_DOMAIN=$($env:AUTH0_DOMAIN)"
    Require-Ok (-not [string]::IsNullOrWhiteSpace($env:AUTH0_AUDIENCE)) 'AUTH0_AUDIENCE is set'
}

# Client user-secrets (PatchAppSettings)
if (-not $SkipClient) {
    $clientCsproj = Join-Path $ClientRepo 'VardyParty/VardyParty.csproj'
    $secretsList = & dotnet user-secrets list --project $clientCsproj 2>$null | Out-String
    $hasDomain = $secretsList -match '(?m)^Auth0:Domain\s*='
    $hasClientId = $secretsList -match '(?m)^Auth0:ClientId\s*='
    $hasAudience = $secretsList -match '(?m)^Auth0:Audience\s*='
    Require-Ok $hasDomain 'Client user-secrets Auth0:Domain'
    Require-Ok $hasClientId 'Client user-secrets Auth0:ClientId'
    Require-Ok $hasAudience 'Client user-secrets Auth0:Audience'
}

# NuGet write PAT — only when pushing (-PushNuget, or the Windows default). A bare Linux run never gets here.
if ($pushStrategiesNuget) {
    $nugetKey = $null
    try { $nugetKey = Get-NugetPushApiKey $envFile } catch {
        Write-Host "  $($_.Exception.Message)" -ForegroundColor DarkYellow
    }
    if ([string]::IsNullOrWhiteSpace($nugetKey)) {
        Write-Host ''
        Write-Host 'GitHub Packages push needs a PAT with write:packages (classic) or Packages: Write (fine-grained),' -ForegroundColor Yellow
        Write-Host 'authorized for SSO on the Vardy-Party org. The read:packages restore token is not enough;' -ForegroundColor Yellow
        Write-Host 'gh auth as Vardy-Party currently has repo/workflow only — not write:packages.' -ForegroundColor Yellow
        Write-Host 'Create: GitHub → Settings → Developer settings → Personal access tokens.' -ForegroundColor DarkGray
        $nugetKey = Read-Host 'Paste NUGET_GITHUB_TOKEN (write:packages)'
        if ($nugetKey) {
            $nugetKey = $nugetKey.Trim()
            $probe = Test-GithubPackagesWriteToken $nugetKey
            if ($probe.Ok) {
                $env:NUGET_GITHUB_TOKEN = $nugetKey
                $save = Read-Host "Save to $envFile as NUGET_GITHUB_TOKEN? [Y/n]"
                if ($save -notmatch '^(n|no)$') {
                    Set-DotEnvValue $envFile 'NUGET_GITHUB_TOKEN' $nugetKey
                    Write-Host "  wrote NUGET_GITHUB_TOKEN to .env ($($probe.Reason))" -ForegroundColor Green
                }
            }
            else {
                Write-Host "  pasted token rejected: $($probe.Reason)" -ForegroundColor Red
                $nugetKey = $null
            }
        }
    }
    Require-Ok (-not [string]::IsNullOrWhiteSpace($nugetKey)) `
        'NUGET_GITHUB_TOKEN with write:packages (validated against api.github.com/user)'
    if ($nugetKey) { $env:NUGET_GITHUB_TOKEN = $nugetKey }

    $nugetUser = $env:NUGET_GITHUB_USERNAME
    if ([string]::IsNullOrWhiteSpace($nugetUser)) { $nugetUser = Get-DotEnvValue $envFile 'NUGET_GITHUB_USERNAME' }
    if ([string]::IsNullOrWhiteSpace($nugetUser)) {
        $nugetUser = Read-Host 'NUGET_GITHUB_USERNAME (GitHub login that owns the PAT)'
        if ($nugetUser) {
            $env:NUGET_GITHUB_USERNAME = $nugetUser.Trim()
            Set-DotEnvValue $envFile 'NUGET_GITHUB_USERNAME' $env:NUGET_GITHUB_USERNAME
        }
    }
    Require-Ok (-not [string]::IsNullOrWhiteSpace($nugetUser)) 'NUGET_GITHUB_USERNAME set (for restore auth)'
}

# Linux snap: on Windows it goes through WSL; on Linux snapcraft runs natively.
if (-not $SkipLocalService -and -not $SkipSnap) {
    if ($IsLinuxHost) {
        $sc = Get-Command snapcraft -ErrorAction SilentlyContinue
        Require-Ok ($null -ne $sc) 'snapcraft available (or pass -SkipSnap)'
    }
    elseif ($IsWindowsHost) {
        $wslCmd = Get-Command wsl.exe -ErrorAction SilentlyContinue
        if (-not $wslCmd) {
            Require-Ok $false 'WSL required for the Linux snap (or pass -SkipSnap)'
        }
        else {
            $sc = & wsl.exe -e bash -lc 'command -v snapcraft' 2>$null
            Require-Ok (-not [string]::IsNullOrWhiteSpace($sc)) 'snapcraft available in WSL (or pass -SkipSnap)'
        }
    }
    else {
        Require-Ok $false 'The Linux snap needs Windows+WSL or Linux (or pass -SkipSnap)'
    }
}

# SDK tools for MSIX (Windows only)
if ($IsWindowsHost -and (-not $SkipLocalService -or -not $SkipClient)) {
    try {
        $null = Find-SdkTool 'makeappx.exe'
        Require-Ok $true 'makeappx.exe (Windows SDK)'
    }
    catch { Require-Ok $false $_.Exception.Message }
    try {
        $null = Find-SdkTool 'signtool.exe'
        Require-Ok $true 'signtool.exe (Windows SDK)'
    }
    catch { Require-Ok $false $_.Exception.Message }
}

if ($preflightErrors.Count -gt 0) {
    Write-Host ''
    Write-Host 'Preflight failed. Fix these before building:' -ForegroundColor Red
    foreach ($e in $preflightErrors) { Write-Host "  - $e" -ForegroundColor Red }
    Write-Host ''
    Write-Host 'Typical sources: this repo''s .env (Auth0, WINDOWS_CERT_PASSWORD; NUGET_* when pushing),' -ForegroundColor Yellow
    Write-Host 'Client user-secrets (Windows), snapcraft (in WSL on Windows), sibling Strategies checkout.' -ForegroundColor Yellow
    throw "Preflight failed with $($preflightErrors.Count) issue(s)."
}

Write-Host "`nPreflight passed." -ForegroundColor Green

# Forward slashes: these reach `dotnet` and Test-Path on Linux as well as Windows.
$localServiceCsproj = Join-Path $repoRoot 'VardyParty.LocalService/VardyParty.LocalService.csproj'
$localNuget = Join-Path $repoRoot 'local-nuget'
$appsettings = Join-Path $repoRoot 'VardyParty.LocalService/appsettings.json'

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$outRoot = Join-Path $repoRoot "artifacts/local-release/$stamp"
New-Item -ItemType Directory -Force -Path $outRoot | Out-Null
Write-Host "Output folder: $outRoot" -ForegroundColor Cyan

# ── Version bumps ───────────────────────────────────────────────────────────
$bumpedLocalService = $null
$bumpedClientDisplay = $null
$clientBuild = $null
if (-not $SkipVersionBump) {
    Write-Host "`n=== Patch version bumps ===" -ForegroundColor Cyan
    if (-not $SkipLocalService) {
        $oldLs = Get-CsprojVersion $localServiceCsproj
        $bumpedLocalService = Step-PatchSemVer $oldLs
        Set-CsprojVersion $localServiceCsproj $bumpedLocalService
        Write-Host "LocalService Version: $oldLs → $bumpedLocalService" -ForegroundColor Green
    }
    if (-not $SkipClient) {
        $versionProps = Join-Path $ClientRepo 'Version.props'
        $propsText = Get-Content -LiteralPath $versionProps -Raw
        if ($propsText -notmatch '<ApplicationDisplayVersion>([^<]+)</ApplicationDisplayVersion>') {
            throw "Could not read ApplicationDisplayVersion from $versionProps"
        }
        $oldDisplay = $Matches[1]
        $bumpedClientDisplay = Step-PatchSemVer $oldDisplay
        Set-ApplicationDisplayVersion $versionProps $bumpedClientDisplay
        if ($propsText -match '<ApplicationVersion>([^<]+)</ApplicationVersion>') {
            $clientBuild = $Matches[1]
        }
        Write-Host "Client ApplicationDisplayVersion: $oldDisplay → $bumpedClientDisplay (build $clientBuild)" -ForegroundColor Green
    }
}

if (-not $clientBuild -and -not $SkipClient) {
    $vp = Get-Content -LiteralPath (Join-Path $ClientRepo 'Version.props') -Raw
    if ($vp -match '<ApplicationVersion>([^<]+)</ApplicationVersion>') { $clientBuild = $Matches[1] }
}
if (-not $bumpedClientDisplay -and -not $SkipClient) {
    $vp = Get-Content -LiteralPath (Join-Path $ClientRepo 'Version.props') -Raw
    if ($vp -match '<ApplicationDisplayVersion>([^<]+)</ApplicationDisplayVersion>') {
        $bumpedClientDisplay = $Matches[1]
    }
}
$lsVersion = if ($bumpedLocalService) { $bumpedLocalService } else { Get-CsprojVersion $localServiceCsproj }

# ── Strategies pack (+ optional GitHub Packages push) ───────────────────────
# Plugin ids come from packaging/strategy-plugins.json; each is packed from the
# sibling Strategies checkout at the version its csproj carries (no csproj rewrite
# unless we are pushing). The host does not reference these packages: the packs are
# unpacked next to each published host further down (Add-LocalStrategyPlugins).
$publishedStrategyVersions = @{}
$builtStrategyNupkgs = @{}
if (-not $SkipLocalService -and -not $SkipStrategiesPack) {
    $nugetLabel = if ($pushStrategiesNuget) { ' → GitHub Packages' } else { '' }
    Write-Host "`n=== Strategies NuGet (tip → local-nuget$nugetLabel) ===" -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $localNuget | Out-Null
    $strategiesArtifacts = Join-Path $StrategiesRepo 'artifacts/nuget'
    New-Item -ItemType Directory -Force -Path $strategiesArtifacts | Out-Null
    $strategyPacks = foreach ($plugin in Get-StrategyPluginManifest) {
        @{ Id = $plugin.id; Rel = "$($plugin.id)/$($plugin.id).csproj" }
    }

    # Every plugin in the manifest is required: a missing project is an error, not a skip.
    $missingProjects = @($strategyPacks | Where-Object { -not (Test-Path -LiteralPath (Join-Path $StrategiesRepo $_.Rel)) })
    if ($missingProjects.Count -gt 0) {
        throw "Strategies checkout $StrategiesRepo is missing: $(($missingProjects | ForEach-Object { $_.Rel }) -join ', ')"
    }

    $nugetApiKey = $null
    if ($pushStrategiesNuget) {
        $nugetApiKey = Get-NugetPushApiKey $envFile
    }

    foreach ($pack in $strategyPacks) {
        $proj = Join-Path $StrategiesRepo $pack.Rel

        if ($pushStrategiesNuget -and -not $SkipVersionBump) {
            # Patch-bump Strategies csproj Version (left dirty for commit), then pack that version.
            $oldVer = Get-CsprojVersion $proj
            $newVer = Step-PatchSemVer $oldVer
            Set-CsprojVersion $proj $newVer
            Write-Host "$($pack.Id) Version: $oldVer → $newVer" -ForegroundColor Green
            $packVersion = $newVer
        }
        else {
            $packVersion = Get-CsprojVersion $proj
            Write-Host "Pack $($pack.Id) $packVersion (csproj Version as is)" -ForegroundColor DarkGray
        }

        # Do NOT pass /p:Version= or /p:PackageVersion= — those flow through the ProjectReference
        # graph and stamp every dependency as the leaf package's version (e.g. V1.Scrape 0.1.10
        # declaring V1 >= 0.1.10 while V1 was only 0.1.4 → NU1605 downgrade).
        & dotnet pack $proj -c $Configuration -o $strategiesArtifacts --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed for $($pack.Id)" }
        $nupkg = Get-ChildItem -LiteralPath $strategiesArtifacts -Filter "$($pack.Id).$packVersion.nupkg" -File |
            Select-Object -First 1
        if (-not $nupkg) { throw "Missing nupkg $($pack.Id).$packVersion" }
        Copy-Item $nupkg.FullName $localNuget -Force
        $publishedStrategyVersions[$pack.Id] = $packVersion
        $builtStrategyNupkgs[$pack.Id] = (Join-Path $localNuget $nupkg.Name)

        if ($pushStrategiesNuget) {
            Write-Host "nuget push $($nupkg.Name) → github-vardy-party" -ForegroundColor Cyan
            & dotnet nuget push $nupkg.FullName `
                --source 'https://nuget.pkg.github.com/Vardy-Party/index.json' `
                --api-key $nugetApiKey `
                --skip-duplicate
            if ($LASTEXITCODE -ne 0) {
                throw "dotnet nuget push failed for $($pack.Id) $packVersion (need write:packages on the PAT)."
            }
        }
    }

}

# The host restores from nuget.org; it takes no Strategies PackageReference. NuGet.config
# still lists the private github-vardy-party source, so set its read credentials when a
# token is available (it is optional: the host restores without one).
if (-not $SkipLocalService) {
    $feedAuthResult = @(& (Join-Path $PSScriptRoot 'ensure-github-packages-auth.ps1') -RepoRoot $repoRoot -Optional)
    if (-not ($feedAuthResult.Count -gt 0 -and ($feedAuthResult[-1] -eq $true))) {
        Write-Host 'No GitHub Packages read token found; continuing. The host restores from nuget.org. A token is only needed to fetch plugins from the feed (-SkipStrategiesPack without a local pack).' -ForegroundColor DarkGray
    }
}

$localMsixDest = $null
$linuxSnapDest = $null
$clientMsixDest = $null
$clientApkDest = $null
$cerDest = $null
$shippedPlugins = [ordered]@{}

function Find-LatestLocalReleaseFile([string]$filter) {
    $root = Join-Path $repoRoot 'artifacts/local-release'
    if (-not (Test-Path -LiteralPath $root)) { return $null }
    return Get-ChildItem -LiteralPath $root -Recurse -Filter $filter -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}

# ── LocalService Windows MSIX (Windows only; -SkipLocalServiceWindows is a no-op elsewhere) ──
if (-not $SkipLocalService -and $SkipLocalServiceWindows -and $IsWindowsHost) {
    Write-Host "`n=== LocalService Windows MSIX (skipped — reuse prior artifact) ===" -ForegroundColor Cyan
    $prior = Find-LatestLocalReleaseFile "VardyParty.LocalService-win-x64-$lsVersion.msix"
    if (-not $prior) {
        $prior = Find-LatestLocalReleaseFile 'VardyParty.LocalService-win-x64-*.msix'
    }
    if (-not $prior) {
        throw "SkipLocalServiceWindows: no prior LocalService MSIX under artifacts/local-release. Drop -SkipLocalServiceWindows or build once."
    }
    $script:localMsixDest = Join-Path $outRoot $prior.Name
    if ($prior.FullName -ne $script:localMsixDest) {
        Copy-Item $prior.FullName $script:localMsixDest -Force
    }
    Write-Host "Reusing $($prior.FullName) → $($script:localMsixDest)" -ForegroundColor Green
}
elseif (-not $SkipLocalService -and $IsWindowsHost) {
    Write-Host "`n=== LocalService Windows MSIX (Auth0 injected) ===" -ForegroundColor Cyan
    Invoke-WithAuth0InjectedAppsettings -AppsettingsPath $appsettings -Action {
        $publishRoot = Join-Path $repoRoot 'artifacts/publish/win-x64'
        $layoutRoot = Join-Path $repoRoot 'artifacts/msix-layout'
        $installers = Join-Path $repoRoot 'artifacts/installers'
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $publishRoot, $layoutRoot
        New-Item -ItemType Directory -Force -Path $publishRoot, $installers | Out-Null

        $lsStampSha = Get-GitHeadSha $repoRoot
        $lsStampProps = Get-ProvenancePublishProps $lsVersion $lsStampSha
        & dotnet publish $localServiceCsproj -c $Configuration -r win-x64 --self-contained true `
            -o $publishRoot --force @lsStampProps
        if ($LASTEXITCODE -ne 0) { throw 'LocalService win-x64 publish failed' }

        Write-Host 'Adding Strategies plugins to the win-x64 layout' -ForegroundColor Cyan
        $script:shippedPlugins['win-x64'] = Add-LocalStrategyPlugins -PublishDir $publishRoot
        $scrapeDll = Get-ChildItem $publishRoot -Filter 'VardyParty.LocalService.V2.Scrape.dll' -Recurse -File | Select-Object -First 1
        if (-not $scrapeDll) { throw 'V2.Scrape.dll missing from publish output after adding the Strategies plugins' }

        $msixVersion = ConvertTo-MsixFourPart $lsVersion
        $appRoot = Join-Path $layoutRoot 'VardyParty.LocalService'
        New-Item -ItemType Directory -Force -Path $appRoot, (Join-Path $layoutRoot 'Assets') | Out-Null
        Copy-Item (Join-Path $publishRoot '*') $appRoot -Recurse -Force
        Copy-Item (Join-Path $repoRoot 'packaging\windows\VardyParty.LocalService.Package\Assets\*') `
            (Join-Path $layoutRoot 'Assets') -Recurse -Force

        $bootstrapperOut = Join-Path $repoRoot 'artifacts\bootstrapper\win-x64'
        & dotnet publish (Join-Path $repoRoot 'packaging\windows\InstallerBootstrapper\InstallerBootstrapper.csproj') `
            -c $Configuration -r win-x64 -o $bootstrapperOut
        if ($LASTEXITCODE -ne 0) { throw 'InstallerBootstrapper publish failed' }
        Copy-Item (Join-Path $bootstrapperOut 'InstallerBootstrapper.exe') (Join-Path $layoutRoot 'InstallerBootstrapper.exe') -Force
        $signtool = Find-SdkTool 'signtool.exe'
        # Sign the embedded bootstrapper before makeappx packs the layout (signing it after pack left the MSIX copy unsigned).
        & $signtool sign /fd SHA256 /f $PfxPath /p $PfxPassword (Join-Path $layoutRoot 'InstallerBootstrapper.exe')
        if ($LASTEXITCODE -ne 0) { throw 'signtool sign failed (InstallerBootstrapper)' }

        [xml]$manifest = Get-Content (Join-Path $repoRoot 'packaging\windows\VardyParty.LocalService.Package\Package.appxmanifest')
        $manifest.Package.Identity.Version = $msixVersion
        $manifest.Save((Join-Path $layoutRoot 'AppxManifest.xml'))

        $makeappx = Find-SdkTool 'makeappx.exe'
        $msixPath = Join-Path $installers 'VardyParty.LocalService-win-x64.msix'
        & $makeappx pack /d $layoutRoot /p $msixPath /o
        if ($LASTEXITCODE -ne 0) { throw 'makeappx pack failed' }
        & $signtool sign /fd SHA256 /f $PfxPath /p $PfxPassword $msixPath
        if ($LASTEXITCODE -ne 0) { throw 'signtool sign failed (LocalService MSIX)' }

        $script:localMsixDest = Join-Path $outRoot "VardyParty.LocalService-win-x64-$lsVersion.msix"
        Copy-Item $msixPath $script:localMsixDest -Force
        Write-Host "LocalService Windows MSIX: $($script:localMsixDest)" -ForegroundColor Green
    }
}

function ConvertTo-BashSingleQuoted([string]$text) {
    return "'" + ($text -replace "'", "'\''") + "'"
}

function Get-SnapcraftPackBashCommand {
    <#
      The one bash command that packs the snap, shared by both hosts: Windows runs it
      through `wsl.exe -e bash -lc`, Linux through `bash -lc`. Keeping it in one place
      keeps the apt refresh, clean and pack steps (and their privilege) identical.

      Privilege: `snapcraft --destructive-mode` installs stage-packages with apt, so it
      runs as root or through passwordless sudo when either exists. The apt index refresh
      only runs in that case. Without root or sudo it still tries unprivileged, with a
      warning, because superseded .deb URLs then 404 often. Decided once, in bash, so a
      missing `sudo` cannot be mistaken for a stale PowerShell $LASTEXITCODE.

      Single line on purpose (CRLF would break `set -euo pipefail` in bash). The
      SNAPCRAFT_OK marker is what the caller checks: wsl.exe often exits 0 when bash fails.
    #>
    param(
        [Parameter(Mandatory)][string]$SnapDir,
        [string]$BuildFor
    )
    $buildForArg = if ($BuildFor) { " --build-for=$BuildFor" } else { '' }
    $steps = @(
        'set -euo pipefail'
        "cd $(ConvertTo-BashSingleQuoted $SnapDir)"
        'chmod +x local-service/VardyParty.LocalService'
        'command -v snapcraft >/dev/null || { echo "snapcraft is not installed" >&2; exit 1; }'
        'rm -rf "$HOME/.cache/snapcraft/download"'
        'if [ "$(id -u)" = 0 ]; then SUDO=; CAN_APT=1; elif command -v sudo >/dev/null 2>&1 && sudo -n true 2>/dev/null; then SUDO="sudo -n"; CAN_APT=1; else SUDO=; CAN_APT=0; echo "WARN: no root and no passwordless sudo; apt indexes are not refreshed and stage-package 404s are common" >&2; fi'
        'if [ "$CAN_APT" = 1 ]; then $SUDO apt-get update -qq || true; fi'
        '$SUDO snapcraft clean --destructive-mode 2>/dev/null || true'
        "`$SUDO snapcraft pack --destructive-mode$buildForArg"
        'echo SNAPCRAFT_OK'
    )
    return ($steps -join '; ')
}

# ── LocalService Linux snap (Windows via WSL; native on Linux) ────────────
if (-not $SkipLocalService -and -not $SkipSnap) {
    # The target follows the host. Windows cross-builds arm64 through WSL (the local WSL
    # is amd64); Linux builds its own architecture natively.
    if ($IsWindowsHost) {
        if (-not (Get-Command wsl.exe -ErrorAction SilentlyContinue)) { throw 'WSL is required to build the Linux snap on Windows. Install WSL + snapcraft, or pass -SkipSnap.' }
        $snapTarget = $snapTargets.arm64
    }
    elseif ($IsLinuxHost) {
        $snapTarget = switch ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
            'X64' { $snapTargets.amd64 }
            'Arm64' { $snapTargets.arm64 }
            default { throw "Unsupported Linux architecture '$_'. Supported: x64, arm64." }
        }
        if (-not (Get-Command snapcraft -ErrorAction SilentlyContinue)) { throw 'snapcraft is required to build the Linux snap. Install snapcraft, or pass -SkipSnap.' }
        if (-not (Get-Command bash -ErrorAction SilentlyContinue)) { throw 'bash is required to run snapcraft.' }
    }
    else {
        throw 'The Linux snap needs Windows+WSL or Linux. Pass -SkipSnap to continue without it.'
    }
    $snapRid = $snapTarget.Rid
    $snapArchTag = $snapTarget.SnapArch
    $snapIsArm64 = $snapArchTag -eq 'arm64'
    Write-Host "`n=== LocalService $snapRid snap ===" -ForegroundColor Cyan

    Invoke-WithAuth0InjectedAppsettings -AppsettingsPath $appsettings -Action {
        $snapPublish = Join-Path $repoRoot "artifacts/publish/$snapRid"
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $snapPublish
        New-Item -ItemType Directory -Force -Path $snapPublish | Out-Null
        $lsStampSha = Get-GitHeadSha $repoRoot
        $lsStampProps = Get-ProvenancePublishProps $lsVersion $lsStampSha
        & dotnet publish $localServiceCsproj -c $Configuration -r $snapRid --self-contained true `
            -o $snapPublish --force @lsStampProps
        if ($LASTEXITCODE -ne 0) { throw "LocalService $snapRid publish failed" }

        Write-Host "Adding Strategies plugins to the $snapRid payload" -ForegroundColor Cyan
        $script:shippedPlugins[$snapRid] = Add-LocalStrategyPlugins -PublishDir $snapPublish

        $snapDir = Join-Path $repoRoot 'snap'
        $payload = Join-Path $snapDir 'local-service'
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $payload
        New-Item -ItemType Directory -Force -Path $payload | Out-Null
        Copy-Item (Join-Path $snapPublish '*') $payload -Recurse -Force

        $snapYaml = Join-Path $snapDir 'snapcraft.yaml'
        $yaml = Get-Content -LiteralPath $snapYaml -Raw
        $yaml = [regex]::Replace($yaml, '(?m)^version:\s*".*"', "version: `"$lsVersion`"")
        # CI stamps build-on:[arm64] on ubuntu-24.04-arm. On Windows the local WSL is
        # amd64, so use the core22 cross plan: build-on amd64 / build-for arm64
        # (payload already linux-arm64). On native Linux leave the amd64 template
        # alone; only an arm64 host needs its build-on rewritten.
        if ($IsWindowsHost) {
            $yaml = [regex]::Replace(
                $yaml,
                '(?ms)^architectures:\s*\r?\n(?:[ \t]*-[^\r\n]*\r?\n)+',
                "architectures:`n  - build-on: [amd64]`n    build-for: [arm64]`n`n"
            )
        }
        elseif ($snapIsArm64) {
            $yaml = [regex]::Replace($yaml, '(?m)^(\s*-\s*build-on:\s*)\[amd64\]', '${1}[arm64]')
        }
        # The checked-in yaml is the amd64 template: amd64 builds use it untouched, arm64
        # builds swap in the arm64 row's values. Either way the yaml must end up pinning
        # the target's Playwright platform, so template drift fails here, not at first run.
        $amd64Template = $snapTargets.amd64
        if ($snapIsArm64) {
            # The multiarch rewrite is a no-op while the yaml has no multiarch paths; keep it
            # so a restored LD_LIBRARY_PATH still gets the right arch.
            $yaml = $yaml.Replace($amd64Template.Multiarch, $snapTarget.Multiarch)
            $yaml = $yaml.Replace($amd64Template.PlaywrightPlatform, $snapTarget.PlaywrightPlatform)
            if ($yaml.Contains($amd64Template.PlaywrightPlatform)) {
                throw "snapcraft.yaml still pins $($amd64Template.PlaywrightPlatform) after the $snapArchTag rewrite"
            }
        }
        if (-not $yaml.Contains("PLAYWRIGHT_HOST_PLATFORM_OVERRIDE: $($snapTarget.PlaywrightPlatform)")) {
            throw "snapcraft.yaml does not pin PLAYWRIGHT_HOST_PLATFORM_OVERRIDE: $($snapTarget.PlaywrightPlatform) for the $snapArchTag snap. Did the template change?"
        }
        $snapYamlBackup = Join-Path ([IO.Path]::GetTempPath()) "snapcraft-$stamp.yaml"
        Copy-Item $snapYaml $snapYamlBackup -Force
        try {
            Set-Content -LiteralPath $snapYaml -Value $yaml -Encoding utf8 -NoNewline
            # Ensure unix line endings for snapcraft
            $unix = (Get-Content -LiteralPath $snapYaml -Raw) -replace "`r`n", "`n"
            [IO.File]::WriteAllText($snapYaml, $unix)

            # snap/*.snap is gitignored and never cleaned: remove old ones so only this run's
            # snap can be picked up (an old one may be root-owned from a sudo snapcraft run).
            foreach ($stale in Get-ChildItem -LiteralPath $snapDir -Filter '*.snap' -File) {
                try { Remove-Item -LiteralPath $stale.FullName -Force -ErrorAction Stop }
                catch { Write-Warning "Could not remove stale $($stale.Name): $($_.Exception.Message)" }
            }

            if ($IsWindowsHost) {
                # Forward slashes: bare backslashes are eaten before wslpath sees them
                # (e.g. C:\Users\… → C:Users… → null stdout → .Trim() NRE).
                $repoWinForWsl = ($repoRoot -replace '\\', '/')
                $repoWslOut = & wsl.exe wslpath -a $repoWinForWsl 2>&1
                if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace("$repoWslOut")) {
                    throw "wslpath failed for '$repoWinForWsl' (exit $LASTEXITCODE): $repoWslOut. Pass -SkipSnap to continue without the snap."
                }
                $snapDirForSnapcraft = ("$repoWslOut").Trim() + '/snap'
                $buildFor = 'arm64'
                Write-Host "Running snapcraft pack (amd64→arm64) in WSL at $snapDirForSnapcraft …" -ForegroundColor Cyan
                $snapcraftOut = & wsl.exe -e bash -lc (Get-SnapcraftPackBashCommand -SnapDir $snapDirForSnapcraft -BuildFor $buildFor) 2>&1
            }
            else {
                Write-Host "Running snapcraft pack (native $snapRid) at $snapDir …" -ForegroundColor Cyan
                $snapcraftOut = & bash -lc (Get-SnapcraftPackBashCommand -SnapDir $snapDir) 2>&1
            }
            $snapcraftText = ($snapcraftOut | Out-String)
            Write-Host $snapcraftText
            if ($snapcraftText -notmatch 'SNAPCRAFT_OK') {
                throw @"
snapcraft pack failed ($snapArchTag snap). It needs root or passwordless sudo for the apt refresh; see DEVELOPMENT.md, 'Linux / WSL builds'.

Retry the snap alone:
  ./scripts/build-local-release.ps1 -SkipVersionBump -SkipStrategiesPack -SkipLocalServiceWindows

$snapcraftText
"@
            }

            # snapcraft names the file <name>_<version>_<arch>.snap.
            $expectedSnapName = "vardyparty-local-service_${lsVersion}_${snapArchTag}.snap"
            $snapFile = Get-Item -LiteralPath (Join-Path $snapDir $expectedSnapName) -ErrorAction SilentlyContinue
            if (-not $snapFile) {
                $found = @(Get-ChildItem -LiteralPath $snapDir -Filter '*.snap' -File | ForEach-Object { $_.Name }) -join ', '
                throw "snapcraft did not produce $expectedSnapName under snap/ (found: $(if ($found) { $found } else { 'no .snap files' }))"
            }
            $script:linuxSnapDest = Join-Path $outRoot "vardyparty-local-service_$snapArchTag-$lsVersion.snap"
            Copy-Item $snapFile.FullName $script:linuxSnapDest -Force
            Write-Host "Linux snap: $($script:linuxSnapDest)" -ForegroundColor Green
        }
        finally {
            Copy-Item $snapYamlBackup $snapYaml -Force
            Remove-Item $snapYamlBackup -Force -ErrorAction SilentlyContinue
        }
    }
}

# ── Client Windows MSIX (signed + PatchAppSettings; Windows only) ───────────
if (-not $SkipClient -and -not $IsWindowsHost) {
    Write-Host "`n=== Client Windows MSIX (skipped — Windows only) ===" -ForegroundColor Yellow
}
if (-not $SkipClient -and $IsWindowsHost) {
    Write-Host "`n=== Client Windows MSIX (PatchAppSettings + sign) ===" -ForegroundColor Cyan
    Push-Location $ClientRepo
    try {
        $sdkVersion = (& dotnet --version)
        if (-not $sdkVersion.StartsWith('11.')) {
            throw "Client needs .NET 11 SDK (got $sdkVersion)"
        }
        $certPath = $PfxPath
        $clientStampSha = Get-GitHeadSha $ClientRepo
        $clientStampProps = Get-ProvenancePublishProps "$bumpedClientDisplay.$clientBuild" $clientStampSha
        $publishArgs = @(
            'publish', './VardyParty/VardyParty.csproj',
            '-f', 'net11.0-windows10.0.19041.0',
            '-c', 'Release',
            '-p:SelfContained=true',
            '-p:RunGenerateBuildInfo=true',
            '-p:RunGenerateSplash=true',
            '-p:PatchAppSettings=true',
            '-p:WindowsPackageType=MSIX',
            '-p:AppxPackageSigningEnabled=true',
            "-p:PackageCertificateKeyFile=$certPath",
            "-p:PackageCertificatePassword=$PfxPassword"
        ) + $clientStampProps
        Write-Host "dotnet $($publishArgs -join ' ')" -ForegroundColor DarkGray
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "Client Windows publish failed ($LASTEXITCODE)" }

        $searchRoots = @(
            (Join-Path $ClientRepo 'VardyParty\bin\Release\net11.0-windows10.0.19041.0\win-x64\AppPackages'),
            (Join-Path $ClientRepo 'VardyParty\bin\Release\net11.0-windows10.0.19041.0\win-x64\publish'),
            (Join-Path $ClientRepo 'VardyParty\AppPackages'),
            (Join-Path $ClientRepo 'VardyParty\bin\Release\net11.0-windows10.0.19041.0\win-x64')
        )
        $msix = $null
        foreach ($root in $searchRoots) {
            if (-not (Test-Path -LiteralPath $root)) { continue }
            $hit = Get-ChildItem -Path $root -Filter '*.msix' -Recurse -File -ErrorAction SilentlyContinue |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($hit) { $msix = $hit; break }
        }
        if (-not $msix) {
            throw 'No Client .msix after signed publish. Check PackageCertificate* / Windows SDK packaging.'
        }

        # Auth0 assert on packaged appsettings
        $winOut = Join-Path $ClientRepo 'VardyParty\bin\Release\net11.0-windows10.0.19041.0\win-x64'
        $appsettingsPath = @(
            (Join-Path $winOut 'appsettings.json'),
            (Join-Path $winOut 'AppX\appsettings.json')
        ) | Where-Object { Test-Path $_ } | Select-Object -First 1
        if ($appsettingsPath) {
            $as = Get-Content $appsettingsPath -Raw | ConvertFrom-Json
            if ([string]::IsNullOrWhiteSpace([string]$as.Auth0.ClientId) -or [string]::IsNullOrWhiteSpace([string]$as.Auth0.Domain)) {
                throw "Packaged Client appsettings has empty Auth0 ClientId/Domain at $appsettingsPath"
            }
            Write-Host "[WIN CHECK] Auth0 Domain=$($as.Auth0.Domain) ClientId=NON_EMPTY" -ForegroundColor Green
        }

        $name = "VardyParty-windows-v$bumpedClientDisplay-b$clientBuild.msix"
        $script:clientMsixDest = Join-Path $outRoot $name
        Copy-Item $msix.FullName $script:clientMsixDest -Force
        Write-Host "Client MSIX: $($script:clientMsixDest)" -ForegroundColor Green

        # Export CER next to artifacts
        $script:cerDest = Join-Path $outRoot 'vardyparty.cer'
        [IO.File]::WriteAllBytes($script:cerDest, $pfx.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    }
    finally {
        Pop-Location
        Write-Host "NOTE: restore Client appsettings if dirty: git -C `"$ClientRepo`" restore VardyParty/appsettings.json" -ForegroundColor Yellow
    }
}

# ── Android APK ─────────────────────────────────────────────────────────────
if (-not $SkipClient -and -not $SkipAndroid) {
    Write-Host "`n=== Android APK (PatchAppSettings) ===" -ForegroundColor Cyan
    Push-Location $ClientRepo
    try {
        & pwsh -NoProfile -File (Join-Path $ClientRepo 'package-android.ps1') -Api $AndroidApi
        if ($LASTEXITCODE -ne 0) { throw "package-android.ps1 failed ($LASTEXITCODE)" }
        $apk = Join-Path $ClientRepo 'VardyParty\bin\Release\net11.0-android\com.vardyparty-Signed.apk'
        if (-not (Test-Path -LiteralPath $apk)) { throw "Expected APK at $apk" }
        $apkName = "VardyParty-android-v$bumpedClientDisplay-b$clientBuild.apk"
        $script:clientApkDest = Join-Path $outRoot $apkName
        Copy-Item $apk $script:clientApkDest -Force
        Write-Host "Android APK: $($script:clientApkDest)" -ForegroundColor Green
    }
    finally {
        Pop-Location
    }
}

# ── Provenance manifest (written locally; nothing is published from here) ───
# provenance.json is a local build record (what went into these artifacts). Nothing
# reads it automatically and nothing is published from it.
# Refresh SHAs after bumps (may still be dirty — recorded separately).
$provenanceShas.localservice = Get-GitHeadSha $repoRoot
if ($ClientRepo) { $provenanceShas.client = Get-GitHeadSha $ClientRepo }
if ($StrategiesRepo) { $provenanceShas.strategies = Get-GitHeadSha $StrategiesRepo }

$artifactHashes = [ordered]@{}
foreach ($pair in @(
        @{ Key = 'localservice_win_msix'; Path = $localMsixDest },
        @{ Key = 'localservice_linux_snap'; Path = $linuxSnapDest },
        @{ Key = 'client_win_msix'; Path = $clientMsixDest },
        @{ Key = 'client_android_apk'; Path = $clientApkDest },
        @{ Key = 'certificate_cer'; Path = $cerDest }
    )) {
    $h = Get-FileSha256 $pair.Path
    if ($h) {
        $artifactHashes[$pair.Key] = [ordered]@{
            path   = $pair.Path
            sha256 = $h
            bytes  = (Get-Item -LiteralPath $pair.Path).Length
        }
    }
}

$dirtyPaths = [ordered]@{
    localservice = @(Test-GitPathDirty $repoRoot @(
            'VardyParty.LocalService/VardyParty.LocalService.csproj'
        ))
    client       = if ($ClientRepo) {
        @(Test-GitPathDirty $ClientRepo @('Version.props'))
    }
    else { @() }
    strategies   = if ($StrategiesRepo) {
        @(Test-GitPathDirty $StrategiesRepo @(
                Get-StrategyPluginManifest | ForEach-Object { "$($_.id)/$($_.id).csproj" }
            ))
    }
    else { @() }
}

$null = Write-ReleaseProvenance -OutDir $outRoot -Payload ([ordered]@{
        stamp              = $stamp
        generatedAtUtc     = (Get-Date).ToUniversalTime().ToString('o')
        localserviceVersion = $lsVersion
        clientDisplayVersion = $bumpedClientDisplay
        clientBuild        = $clientBuild
        commits            = $provenanceShas
        strategyPlugins    = $shippedPlugins
        artifacts          = $artifactHashes
        dirtyVersionFiles  = $dirtyPaths
        buildOnly          = $true
    })

Write-Host "`n=== Done ===" -ForegroundColor Cyan
Write-Host "Artifacts: $outRoot"
Get-ChildItem $outRoot -File | ForEach-Object {
    Write-Host ("  {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB))
}
if ($bumpedLocalService -and (@(Test-GitPathDirty $repoRoot @('VardyParty.LocalService/VardyParty.LocalService.csproj')).Count -gt 0)) {
    Write-Host "Commit LocalService version before the M3U8-resolver release: $lsVersion in $localServiceCsproj" -ForegroundColor Yellow
}
if ($bumpedClientDisplay -and $ClientRepo -and (@(Test-GitPathDirty $ClientRepo @('Version.props')).Count -gt 0)) {
    Write-Host "Commit Client Version.props before the M3U8-resolver release: $bumpedClientDisplay (build $clientBuild)" -ForegroundColor Yellow
}
if ($pushStrategiesNuget -and $publishedStrategyVersions.Count -gt 0) {
    Write-Host "Pushed Strategies packs. Commit the Strategies Version bumps and set these versions in packaging/strategy-plugins.json, then run the M3U8-resolver release." -ForegroundColor Yellow
    foreach ($id in ($publishedStrategyVersions.Keys | Sort-Object)) {
        Write-Host "  $id → $($publishedStrategyVersions[$id])"
    }
}
