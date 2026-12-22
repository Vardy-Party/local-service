# Runs the bash tests for update-open-prs-from-main.sh (throwaway git repositories,
# stub gh) so the required "Script tests" check covers them on every PR.
Describe 'update-open-prs-from-main.sh' {
    It 'passes its bash test suite' {
        $bash = $null
        foreach ($c in @('C:\Program Files\Git\bin\bash.exe', 'C:\Program Files\Git\usr\bin\bash.exe')) {
            if (Test-Path $c) { $bash = $c; break }
        }
        if (-not $bash) { $bash = (Get-Command bash -ErrorAction Stop).Source }
        $test = Join-Path $PSScriptRoot 'update-open-prs-from-main.test.sh'
        $out = & $bash $test 2>&1 | Out-String
        Write-Host $out
        $LASTEXITCODE | Should -Be 0
        $out | Should -Match '\d+ passed, 0 failed'
    }
}
