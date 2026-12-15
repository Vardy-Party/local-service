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

function Test-RequiredCiJobsPassed {
    [CmdletBinding()]
    param([AllowEmptyCollection()][object[]]$Jobs = @())

    $problems = @()
    foreach ($name in Get-RequiredCiJobNames) {
        $matches = @($Jobs | Where-Object { $_.name -eq $name })
        if ($matches.Count -eq 0) {
            $problems += "${name}: missing"
        }
        elseif (@($matches | Where-Object { $_.conclusion -ne 'success' }).Count -gt 0) {
            $bad = $matches | Where-Object { $_.conclusion -ne 'success' } | Select-Object -First 1
            $problems += "${name}: $($bad.conclusion)"
        }
    }

    return [pscustomobject]@{ Passed = ($problems.Count -eq 0); Problems = $problems }
}
