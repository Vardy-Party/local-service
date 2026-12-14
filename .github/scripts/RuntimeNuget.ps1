# Runtime NuGet contract between public local-service and private M3U8-resolver.
#
# local-service publishes one nupkg per RID:
#   VardyParty.LocalService.Runtime.<rid>
# The nupkg is the self-contained host. Plugin DLLs are not
# referenced or packed by this repo. M3U8-resolver copies them in from the
# plugin feed when it builds the release.

Set-StrictMode -Version Latest

function Get-PluginPackages {
    param([Parameter(Mandatory)][string]$DepsPath)

    $deps = Get-Content -LiteralPath $DepsPath -Raw | ConvertFrom-Json
    $packages = @()
    foreach ($entry in $deps.libraries.PSObject.Properties) {
        if ($entry.Value.type -ne 'package') { continue }
        $slash = $entry.Name.LastIndexOf('/')
        if ($slash -lt 1) { continue }
        $id = $entry.Name.Substring(0, $slash)
        $version = $entry.Name.Substring($slash + 1)
        if ($id -notlike 'VardyParty.LocalService.*') { continue }
        $packages += [pscustomobject]@{
            Id      = $id
            Version = $version
            Key     = $entry.Name
        }
    }
    return @($packages)
}

function Get-PluginAssemblyNames {
    param(
        [Parameter(Mandatory)]$Deps,
        [Parameter(Mandatory)][string[]]$PackageKeys
    )

    $names = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($targetEntry in $Deps.targets.PSObject.Properties) {
        $target = $targetEntry.Value
        foreach ($key in $PackageKeys) {
            $pkgProp = $target.PSObject.Properties[$key]
            if (-not $pkgProp) { continue }
            foreach ($section in @('runtime', 'native')) {
                $sectionNode = $pkgProp.Value.PSObject.Properties[$section]
                if (-not $sectionNode) { continue }
                foreach ($asset in $sectionNode.Value.PSObject.Properties.Name) {
                    [void]$names.Add([IO.Path]::GetFileName($asset))
                }
            }
        }
    }
    return @($names)
}

# Every file under the publish directory, dot-prefixed files and folders
# included. On Linux and macOS PowerShell treats those as hidden, so
# Get-ChildItem needs -Force to see them. The Playwright driver lives in
# `.playwright/` and was silently left out of the linux nupkgs (1.2.1) until
# -Force was added. Packing, the pack check, and the plugin guards all list
# files through this one helper so they cannot disagree about what exists.
function Get-PublishFiles {
    param(
        [Parameter(Mandatory)][string]$PublishDir,
        [string]$Filter
    )

    $params = @{ LiteralPath = $PublishDir; Recurse = $true; File = $true; Force = $true }
    if ($Filter) { $params.Filter = $Filter }
    return @(Get-ChildItem @params)
}

function Remove-PluginAssemblies {
    param([Parameter(Mandatory)][string]$PublishDir)

    $depsPath = Join-Path $PublishDir 'VardyParty.LocalService.deps.json'
    if (-not (Test-Path -LiteralPath $depsPath)) {
        throw "deps.json not found in $PublishDir"
    }

    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    $packages = @(Get-PluginPackages -DepsPath $depsPath)
    if ($packages.Count -eq 0) {
        return @()
    }

    $names = @(Get-PluginAssemblyNames -Deps $deps -PackageKeys @($packages.Key))
    $removed = @()
    foreach ($name in $names) {
        $matches = @(Get-PublishFiles -PublishDir $PublishDir -Filter $name)
        foreach ($file in $matches) {
            Remove-Item -LiteralPath $file.FullName -Force
            $removed += $file.Name
            foreach ($extraExt in @('.pdb', '.xml')) {
                $extra = [IO.Path]::ChangeExtension($file.FullName, $extraExt)
                if (Test-Path -LiteralPath $extra) {
                    Remove-Item -LiteralPath $extra -Force
                }
            }
        }
    }
    return @($removed)
}

function Assert-PublishHasNoPlugins {
    param([Parameter(Mandatory)][string]$PublishDir)

    $depsPath = Join-Path $PublishDir 'VardyParty.LocalService.deps.json'
    $deps = Get-Content -LiteralPath $depsPath -Raw | ConvertFrom-Json
    $packages = @(Get-PluginPackages -DepsPath $depsPath)
    if ($packages.Count -eq 0) {
        return
    }
    $names = @(Get-PluginAssemblyNames -Deps $deps -PackageKeys @($packages.Key))
    $left = @()
    foreach ($name in $names) {
        $left += @(Get-PublishFiles -PublishDir $PublishDir -Filter $name)
    }
    if ($left.Count -gt 0) {
        $list = ($left | ForEach-Object { $_.FullName }) -join ', '
        throw "Plugin assemblies are still in the publish output: $list"
    }
}

# Relative paths (forward slashes) of every publish file, from Get-PublishFiles.
function Get-PublishRelativeFiles {
    param([Parameter(Mandatory)][string]$PublishDir)

    $root = (Resolve-Path -LiteralPath $PublishDir).Path.TrimEnd('\', '/')
    return @(Get-PublishFiles -PublishDir $PublishDir | ForEach-Object {
        $_.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
    })
}

# The Playwright driver (Node binary plus the playwright package) that
# Microsoft.Playwright copies next to the host. Without it the host cannot start
# the Playwright driver, so the snap/MSIX built from the package cannot launch
# or install Chromium. Microsoft.Playwright 1.58 ships playwright.ps1 only, not
# playwright.sh, so that file is not required.
function Assert-PublishHasPlaywrightDriver {
    param([Parameter(Mandatory)][string]$PublishDir)

    $files = @(Get-PublishRelativeFiles -PublishDir $PublishDir)
    $missing = @()
    if (-not ($files -contains '.playwright/package/cli.js')) { $missing += '.playwright/package/cli.js' }
    if (-not @($files | Where-Object { $_ -cmatch '^\.playwright/node/[^/]+/node(\.exe)?$' })) {
        $missing += '.playwright/node/<platform>/node'
    }
    if ($missing.Count -gt 0) {
        throw "Publish output is missing the Playwright driver: $($missing -join ', ') (in $PublishDir)"
    }
}

# Every file in the publish directory must be an entry in the nupkg.
function Assert-NupkgHasPublishFiles {
    param(
        [Parameter(Mandatory)][string]$Nupkg,
        [Parameter(Mandatory)][string]$PublishDir
    )

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Nupkg)
    try {
        $entries = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $zip.Entries) { [void]$entries.Add($entry.FullName.Replace('\', '/')) }
    }
    finally { $zip.Dispose() }

    $missing = @(Get-PublishRelativeFiles -PublishDir $PublishDir | Where-Object { -not $entries.Contains("tools/publish/$_") })
    if ($missing.Count -gt 0) {
        $sample = ($missing | Select-Object -First 5) -join ', '
        throw "Nupkg is missing $($missing.Count) publish file(s), for example: $sample"
    }
}

function New-RuntimePackageReadme {
    param(
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$Version,
        [string]$ChangelogPath
    )

    $rid = if ($PackageId -match '^VardyParty\.LocalService\.Runtime\.(.+)$') { $Matches[1] } else { 'unknown' }
    $readme = @"
# $PackageId

**Version:** $Version

Self-contained LocalService host for RID ``$rid``. Plugin assemblies are not included.

Packaging input only — not an end-user installer. Do not install a Windows/Linux/macOS service from this package.

## Consume into an installer (MSIX / snap / etc.)

1. Authenticate to ``https://nuget.pkg.github.com/Vardy-Party/index.json`` (token with ``read:packages``).
2. Download this package at version ``$Version``.
3. Expand the nupkg; use ``tools/publish/`` as the self-contained host tree.
4. Overlay plugin DLLs from the plugin packages on the same feed (pins in private M3U8-resolver ``packaging/strategy-plugins.json``).
5. Package that directory as an installer for this RID (MSIX on win-x64, snap on linux). ``osx-x64`` is no longer published; there is no macOS installer.

Private [M3U8-resolver](https://github.com/Vardy-Party/M3U8-resolver) does this via ``scripts/install-published-runtime.ps1`` and ``release-from-public-runtime``.
"@
    if (-not [string]::IsNullOrWhiteSpace($ChangelogPath) -and (Test-Path -LiteralPath $ChangelogPath)) {
        $changelog = (Get-Content -LiteralPath $ChangelogPath -Raw).Trim()
        if (-not [string]::IsNullOrWhiteSpace($changelog)) {
            $readme = "$readme`r`n`r`n$changelog"
        }
    }
    return $readme.TrimEnd() + "`r`n"
}

function New-RuntimeNupkg {
    param(
        [Parameter(Mandatory)][string]$PublishDir,
        [Parameter(Mandatory)][string]$PackageId,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$OutputPath,
        [string]$ChangelogPath,
        [switch]$RequirePlaywrightDriver
    )

    Assert-PublishHasNoPlugins -PublishDir $PublishDir
    if ($RequirePlaywrightDriver) {
        Assert-PublishHasPlaywrightDriver -PublishDir $PublishDir
    }
    $outDir = Split-Path -Parent $OutputPath
    if ($outDir) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
    if (Test-Path -LiteralPath $OutputPath) { Remove-Item -LiteralPath $OutputPath -Force }

    if ([string]::IsNullOrWhiteSpace($ChangelogPath)) {
        $repoRoot = Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')
        $ChangelogPath = Join-Path $repoRoot 'packaging/RUNTIME_CHANGELOG.md'
    }
    if (-not (Test-Path -LiteralPath $ChangelogPath)) {
        throw "Runtime changelog not found: $ChangelogPath"
    }

    $readme = New-RuntimePackageReadme -PackageId $PackageId -Version $Version -ChangelogPath $ChangelogPath

    $nuspec = @"
<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://schemas.microsoft.com/packaging/2010/07/nuspec.xsd">
  <metadata>
    <id>$PackageId</id>
    <version>$Version</version>
    <authors>VardyParty</authors>
    <description>Self-contained VardyParty Local Service host for one RID. Plugin assemblies are not included. Packaging input only — not an end-user installer.</description>
    <readme>README.md</readme>
    <repository type="git" url="https://github.com/Vardy-Party/local-service" />
  </metadata>
</package>
"@
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($OutputPath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $utf8 = [Text.UTF8Encoding]::new($false)
        $nuspecEntry = $zip.CreateEntry("$PackageId.nuspec", [IO.Compression.CompressionLevel]::Optimal)
        $writer = New-Object IO.StreamWriter($nuspecEntry.Open(), $utf8)
        try { $writer.Write($nuspec) } finally { $writer.Dispose() }

        $readmeEntry = $zip.CreateEntry('README.md', [IO.Compression.CompressionLevel]::Optimal)
        $readmeWriter = New-Object IO.StreamWriter($readmeEntry.Open(), $utf8)
        try { $readmeWriter.Write($readme) } finally { $readmeWriter.Dispose() }

        $root = (Resolve-Path -LiteralPath $PublishDir).Path.TrimEnd('\', '/')
        # Same listing as the guards and the pack check (includes `.playwright` on Linux).
        foreach ($file in Get-PublishFiles -PublishDir $PublishDir) {
            $relative = $file.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
            $entry = $zip.CreateEntry("tools/publish/$relative", [IO.Compression.CompressionLevel]::Optimal)
            $input = [IO.File]::OpenRead($file.FullName)
            try {
                $output = $entry.Open()
                try { $input.CopyTo($output) } finally { $output.Dispose() }
            }
            finally { $input.Dispose() }
        }
    }
    finally { $zip.Dispose() }

    Assert-NupkgHasPublishFiles -Nupkg $OutputPath -PublishDir $PublishDir
}

function Expand-RuntimeNupkg {
    param(
        [Parameter(Mandatory)][string]$Nupkg,
        [Parameter(Mandatory)][string]$Destination
    )

    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Nupkg)
    try {
        $prefix = 'tools/publish/'
        $found = $false
        foreach ($entry in $zip.Entries) {
            $name = $entry.FullName.Replace('\', '/')
            if (-not $name.StartsWith($prefix) -or $name.EndsWith('/')) { continue }
            $found = $true
            $relative = $name.Substring($prefix.Length)
            $target = Join-Path $Destination ($relative.Replace('/', [IO.Path]::DirectorySeparatorChar))
            $parent = Split-Path -Parent $target
            if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
            $stream = $entry.Open()
            try {
                $file = [IO.File]::Create($target)
                try { $stream.CopyTo($file) } finally { $file.Dispose() }
            }
            finally { $stream.Dispose() }
        }
        if (-not $found) { throw "Nupkg has no tools/publish payload: $Nupkg" }
    }
    finally { $zip.Dispose() }
}

function Get-NupkgLibAssemblyNames {
    param([Parameter(Mandatory)][string]$Nupkg)

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($Nupkg)
    try {
        $preferred = @($zip.Entries | Where-Object {
            $name = $_.FullName.Replace('\', '/')
            $name -like 'lib/net11.0/*.dll'
        } | ForEach-Object { [IO.Path]::GetFileName($_.FullName) })
        if ($preferred.Count -gt 0) { return @($preferred) }
        return @($zip.Entries | Where-Object {
            $name = $_.FullName.Replace('\', '/')
            $name -like 'lib/*/*.dll'
        } | ForEach-Object { [IO.Path]::GetFileName($_.FullName) })
    }
    finally { $zip.Dispose() }
}

function Add-PluginAssemblies {
    param(
        [Parameter(Mandatory)][string]$PublishDir,
        [Parameter(Mandatory)][string]$PluginNupkg,
        [Parameter(Mandatory)][string[]]$AssemblyNames
    )

    $wanted = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $AssemblyNames) { [void]$wanted.Add($name) }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($PluginNupkg)
    try {
        foreach ($entry in $zip.Entries) {
            $leaf = [IO.Path]::GetFileName($entry.FullName)
            if (-not $wanted.Contains($leaf)) { continue }
            $target = Join-Path $PublishDir $leaf
            $stream = $entry.Open()
            try {
                $file = [IO.File]::Create($target)
                try { $stream.CopyTo($file) } finally { $file.Dispose() }
            }
            finally { $stream.Dispose() }
        }
    }
    finally { $zip.Dispose() }

    $missing = @()
    foreach ($name in $AssemblyNames) {
        if (-not (Test-Path -LiteralPath (Join-Path $PublishDir $name))) { $missing += $name }
    }
    if ($missing.Count -gt 0) {
        throw "Plugin nupkg is missing assemblies: $($missing -join ', ')"
    }
}

function Get-GitHubNuGetPackageUrl {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$Version,
        [string]$Owner = 'Vardy-Party'
    )
    $idLower = $Id.ToLowerInvariant()
    $versionLower = $Version.ToLowerInvariant()
    return "https://nuget.pkg.github.com/$Owner/download/$idLower/$versionLower/$idLower.$versionLower.nupkg"
}

function Save-GitHubNuGetPackage {
    param(
        [Parameter(Mandatory)][string]$Id,
        [Parameter(Mandatory)][string]$Version,
        [Parameter(Mandatory)][string]$OutFile,
        [string]$Token,
        [string]$Owner = 'Vardy-Party'
    )
    $parent = Split-Path -Parent $OutFile
    if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
    $headers = @{ Accept = 'application/octet-stream'; 'X-GitHub-Api-Version' = '2022-11-28' }
    if (-not [string]::IsNullOrWhiteSpace($Token)) {
        $basic = [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("x-access-token:$Token"))
        $headers.Authorization = "Basic $basic"
    }
    Invoke-WebRequest -Uri (Get-GitHubNuGetPackageUrl -Id $Id -Version $Version -Owner $Owner) -Headers $headers -OutFile $OutFile
}

function Assert-LocalServiceDispatch {
    param([string]$RunUrl, [string]$Sha)
    if ([string]::IsNullOrWhiteSpace($RunUrl) -and [string]::IsNullOrWhiteSpace($Sha)) { return $false }
    if ($RunUrl -notmatch '^https://github\.com/Vardy-Party/local-service/actions/runs/\d+$') {
        throw "run_url must be a Vardy-Party/local-service Actions run URL."
    }
    if ($Sha -notmatch '^[0-9a-fA-F]{40}$') {
        throw "source_sha must be a 40-character hex SHA."
    }
    return $true
}
