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

Describe 'update-open-prs-from-main.yml' {
    BeforeAll {
        $script:Yaml = (Get-Content -Raw (Join-Path $PSScriptRoot '..' 'workflows' 'update-open-prs-from-main.yml')) -replace "`r", ''
    }

    It 'pushes with UPDATE_PRS_TOKEN when there is one, and with the workflow token otherwise' {
        # Arrange
        $expected = 'token: ${{ secrets.UPDATE_PRS_TOKEN || github.token }}'

        # Act
        $found = $script:Yaml.Contains($expected)

        # Assert
        $found | Should -BeTrue
    }

    It 'reads the token from the main-only pr-updates environment' {
        # Arrange
        $pattern = '(?m)^    environment: pr-updates$'

        # Act
        $found = $script:Yaml -match $pattern

        # Assert
        $found | Should -BeTrue
    }

    It 'dispatches CI only when there is no UPDATE_PRS_TOKEN' {
        # Arrange
        $pattern = "(?m)^\s*DISPATCH_CI: .*secrets\.UPDATE_PRS_TOKEN == '' && "

        # Act
        $found = $script:Yaml -match $pattern

        # Assert
        $found | Should -BeTrue
    }

    It 'hands the token to nothing but the checkout: no script can print it' {
        # Arrange
        $uses = [regex]::Matches($script:Yaml, '\$\{\{[^}]*secrets\.UPDATE_PRS_TOKEN[^}]*\}\}')

        # Act
        $keys = @($uses | ForEach-Object {
            $before = $script:Yaml.Substring(0, $_.Index)
            $before.Substring($before.LastIndexOf("`n") + 1).Trim()
        })

        # Assert
        $keys | Should -Be @('token:', 'DISPATCH_CI:')
    }
}
