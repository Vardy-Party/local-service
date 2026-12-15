# Decides whether the CI run on main may publish the runtime NuGets. Pure: it takes the
# job records of that CI run (name, conclusion). Used by publish-runtime-nugets.yml.
#
# The publish depends on the REQUIRED jobs only (the branch-protection contexts). The
# macOS job is informational: hosted macOS runners often cancel for capacity, which makes
# the whole CI run "failure" although every required job passed. It is deliberately not
# listed here, so its result (success, failure, cancelled, missing) never matters.

function Get-RequiredCiJobNames {
    return @(
        'Build + Test (ubuntu-latest-amd64)',
        'Build + Test (windows-latest)',
        'Build + Test (ubuntu-24.04-arm)',
        'Script tests (ubuntu-latest)',
        'Script tests (windows-latest)',
        'Pack shared NuGets (Client)'
    )
}

# Missing is a required job with no record at all: either the CI run is incomplete or a job
# was renamed in ci.yml (name drift). Failed is a job that ran and did not succeed: a normal
# "do not publish". The workflow fails the gate on Missing so drift is red, not silent.
function Test-RequiredCiJobsPassed {
    [CmdletBinding()]
    param([AllowEmptyCollection()][object[]]$Jobs = @())

    $problems = @()
    $missing = @()
    $failed = @()
    foreach ($name in Get-RequiredCiJobNames) {
        $records = @($Jobs | Where-Object { $_.name -eq $name })
        $firstBad = $records | Where-Object { $_.conclusion -ne 'success' } | Select-Object -First 1
        if ($records.Count -eq 0) {
            $missing += $name
            $problems += "${name}: missing"
        }
        elseif ($null -ne $firstBad) {
            $failed += $name
            $problems += "${name}: $($firstBad.conclusion)"
        }
    }

    return [pscustomobject]@{
        Passed   = ($problems.Count -eq 0)
        Problems = $problems
        Missing  = $missing
        Failed   = $failed
    }
}

# The job names a ci.yml produces (job-level "name:" lines; a "${{ matrix.os }}" or
# "${{ matrix.name }}" name is expanded from the matrix in the same file). Used by the tests
# to prove the required names above still exist, so renaming a CI job fails in review.
function Get-CiJobNames {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CiYamlPath)

    $text = Get-Content -LiteralPath $CiYamlPath -Raw
    $osList = @()
    $osMatch = [regex]::Match($text, '(?m)^\s+os:\s*\[(?<list>[^\]]+)\]')
    if ($osMatch.Success) {
        $osList = @($osMatch.Groups['list'].Value -split ',' | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    }
    $matrixNames = @([regex]::Matches($text, '(?m)^[ \t]+- name:[ \t]*(?<n>[^$\r\n]+?)[ \t]*\r?\n[ \t]+os:') | ForEach-Object { $_.Groups['n'].Value })

    $names = @()
    foreach ($m in [regex]::Matches($text, '(?m)^    name:\s*(?<n>.+?)\s*$')) {
        $n = $m.Groups['n'].Value
        if ($n -eq '${{ matrix.name }}') {
            $names += $matrixNames
        }
        elseif ($n -like '*${{ matrix.os }}*') {
            $names += @($osList | ForEach-Object { $n.Replace('${{ matrix.os }}', $_) })
        }
        else {
            $names += $n
        }
    }

    return $names
}
