# Decides whether a pull request changes documentation only, so ci.yml can skip its build and test steps (local-service #65).
# Dot-sourced by the tests; run with -EventName to write docs_only=true|false to GITHUB_OUTPUT.
[CmdletBinding()]
param(
    [string]$EventName,
    [string]$BaseRef,
    [string]$RepositoryRoot = '.'
)

# Markdown that is an input to a shipped package, so a change to it must still build.
$script:PackagedMarkdown = @('packaging/RUNTIME_CHANGELOG.md', 'VardyParty.LocalService.Client.md')

function Test-DocumentationPath {
    param([Parameter(Mandatory)][string]$Path)
    # Only known documentation counts: every other kind of file builds.
    return $Path.EndsWith('.md', [System.StringComparison]::OrdinalIgnoreCase) -and ($script:PackagedMarkdown -notcontains $Path)
}

function Test-DocumentationOnlyChange {
    param([string[]]$Paths)
    $changed = @($Paths | Where-Object { $_ })
    if ($changed.Count -eq 0) {
        return $false
    }

    return @($changed | Where-Object { -not (Test-DocumentationPath -Path $_) }).Count -eq 0
}

function Get-DocumentationOnly {
    param([string]$EventName, [string]$BaseRef, [string]$RepositoryRoot = '.')
    # Pushes to main always build: a skip there could follow a failed or cancelled code run and report main green.
    if ($EventName -ne 'pull_request') {
        return $false
    }

    # Checks attach to the head commit, so a docs-only diff against another branch must not add
    # skipped-but-green required checks to a commit that main may merge.
    if ($BaseRef -ne 'main') {
        return $false
    }

    # A pull_request checkout is the merge commit, so its first parent is the base (needs fetch-depth 2).
    # --no-renames lists the old path too, so renaming code to .md is not "documentation".
    $paths = & git -C $RepositoryRoot -c core.quotepath=off diff --no-renames --name-only 'HEAD^1' HEAD 2>$null
    if ($LASTEXITCODE -ne 0) {
        Write-Host '::warning::Could not list the changed files; building.'
        return $false
    }

    return Test-DocumentationOnlyChange -Paths $paths
}

if ($EventName) {
    $docsOnly = (Get-DocumentationOnly -EventName $EventName -BaseRef $BaseRef -RepositoryRoot $RepositoryRoot).ToString().ToLowerInvariant()
    Write-Host "Documentation-only pull request: $docsOnly"
    if ($env:GITHUB_OUTPUT) {
        "docs_only=$docsOnly" | Out-File -FilePath $env:GITHUB_OUTPUT -Append -Encoding utf8
    }

    exit 0
}
