# Helpers for scripts/build-local-release.ps1, kept apart so Pester can exercise them.
# Dot-source this file. It deliberately sets no strict mode: the caller is not strict-mode clean.

function Resolve-DefaultPfxPath {
    <#
      The PFX the preflight should check: the explicit path, else certs/vardyparty.pfx in the Client
      repo. $null when there is no explicit path and no Client repo to take the default from.
      -ClientRepoLookupFailed means that failure was already reported, so nothing is looked up and
      $LookupError stays empty. Otherwise a failed lookup puts its message in $LookupError.
    #>
    param(
        [string]$PfxPath,
        [string]$ClientRepo,
        [switch]$ClientRepoLookupFailed,
        [Parameter(Mandatory)][scriptblock]$ResolveClientRepo,
        [ref]$LookupError
    )

    if (-not [string]::IsNullOrWhiteSpace($PfxPath)) { return $PfxPath }
    if ($ClientRepoLookupFailed) { return $null }
    try {
        $repo = & $ResolveClientRepo $ClientRepo
        return Join-Path $repo 'certs/vardyparty.pfx'
    }
    catch {
        if ($LookupError) { $LookupError.Value = $_.Exception.Message }
        return $null
    }
}
