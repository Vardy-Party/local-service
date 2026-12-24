# Run by ci.yml (job "Script tests") on Linux and Windows.
BeforeAll {
    . (Join-Path $PSScriptRoot 'BuildLocalRelease.ps1')
    $script:Script = (Resolve-Path (Join-Path $PSScriptRoot '..' '..' 'scripts' 'build-local-release.ps1')).Path
}

Describe 'build-local-release.ps1' {
    It 'parses' {
        # Arrange
        $errors = $null

        # Act
        $null = [System.Management.Automation.Language.Parser]::ParseFile($script:Script, [ref]$null, [ref]$errors)

        # Assert
        $errors | Should -BeNullOrEmpty
    }
}

Describe 'Resolve-DefaultPfxPath' {
    It 'takes an explicit path without looking for the Client repo' {
        # Arrange
        $state = @{ Lookups = 0 }

        # Act
        $path = Resolve-DefaultPfxPath -PfxPath 'mine.pfx' -ResolveClientRepo { $state.Lookups++; 'unused' }

        # Assert
        $path | Should -Be 'mine.pfx'
        $state.Lookups | Should -Be 0
    }

    It 'takes the default from the Client repo it finds' {
        # Arrange
        $found = Join-Path $TestDrive 'Client'

        # Act
        $path = Resolve-DefaultPfxPath -ResolveClientRepo { $found }

        # Assert
        $path | Should -Be (Join-Path $found 'certs' 'vardyparty.pfx')
    }

    It 'hands an already resolved Client repo to the resolver' {
        # Arrange
        $resolved = Join-Path $TestDrive 'ElsewhereClient'

        # Act
        $path = Resolve-DefaultPfxPath -ClientRepo $resolved -ResolveClientRepo { param($repo) $repo }

        # Assert
        $path | Should -Be (Join-Path $resolved 'certs' 'vardyparty.pfx')
    }

    It 'returns nothing and says why when the Client repo is missing' {
        # Arrange
        $why = $null

        # Act
        $path = Resolve-DefaultPfxPath -ResolveClientRepo { throw 'no sibling here' } -LookupError ([ref]$why)

        # Assert
        $path | Should -BeNullOrEmpty
        $why | Should -Be 'no sibling here'
    }

    It 'does not repeat a Client repo failure that was already reported' {
        # Arrange
        $why = $null
        $state = @{ Lookups = 0 }

        # Act
        $path = Resolve-DefaultPfxPath -ClientRepoLookupFailed -ResolveClientRepo { $state.Lookups++ } -LookupError ([ref]$why)

        # Assert
        $path | Should -BeNullOrEmpty
        $why | Should -BeNullOrEmpty
        $state.Lookups | Should -Be 0
    }
}

# Windows only: on Linux the script skips the Client, so with these switches the preflight would pass and build.
Describe 'build-local-release.ps1 preflight without a Client repo' -Skip:(-not $IsWindows) {
    BeforeAll {
        # A copy of just what the preflight loads, in a folder with no sibling Client repo.
        $checkout = Join-Path $TestDrive 'alone' 'local-service'
        $null = New-Item -ItemType Directory -Force -Path (Join-Path $checkout 'scripts'), (Join-Path $checkout '.github' 'scripts')
        Copy-Item -LiteralPath $script:Script -Destination (Join-Path $checkout 'scripts')
        foreach ($helper in 'RuntimeNuget.ps1', 'BuildLocalRelease.ps1') {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $helper) -Destination (Join-Path $checkout '.github' 'scripts')
        }
        $script:Copy = Join-Path $checkout 'scripts' 'build-local-release.ps1'

        $script:SavedEnv = @{ AUTH0_DOMAIN = $env:AUTH0_DOMAIN; AUTH0_AUDIENCE = $env:AUTH0_AUDIENCE }
        $env:AUTH0_DOMAIN = 'auth.example.test'
        $env:AUTH0_AUDIENCE = 'https://api.example.test'

        function Invoke-Preflight([string[]]$Arguments) {
            $output = & pwsh -NoProfile -NonInteractive -File $script:Copy -SkipPluginsPack -SkipSnap -PfxPassword x @Arguments 2>&1 | Out-String
            [pscustomobject]@{ ExitCode = $LASTEXITCODE; Output = $output }
        }
    }

    AfterAll {
        $env:AUTH0_DOMAIN = $script:SavedEnv.AUTH0_DOMAIN
        $env:AUTH0_AUDIENCE = $script:SavedEnv.AUTH0_AUDIENCE
    }

    It 'reaches the summary with the missing repo reported once' {
        # Arrange
        $arguments = @()

        # Act
        $run = Invoke-Preflight $arguments

        # Assert
        $run.ExitCode | Should -Not -Be 0
        $run.Output | Should -Match 'Preflight failed\. Fix these before building'
        $run.Output | Should -Match '- Client repo: Could not find sibling repo'
        $run.Output | Should -Not -Match 'empty string|PFX file|user-secrets Auth0'
    }

    It 'reaches the summary when -ClientRepo names a folder that is not there' {
        # Arrange
        $arguments = @('-ClientRepo', (Join-Path $TestDrive 'nowhere'))

        # Act
        $run = Invoke-Preflight $arguments

        # Assert
        $run.Output | Should -Match 'Preflight failed\. Fix these before building'
        $run.Output | Should -Match '- Client repo:'
        $run.Output | Should -Not -Match 'PFX file|user-secrets Auth0'
    }

    It 'asks for a PFX when the Client build is skipped and there is no repo to take it from' {
        # Arrange
        $arguments = @('-SkipClient')

        # Act
        $run = Invoke-Preflight $arguments

        # Assert
        $run.Output | Should -Match '- PFX file: no -PfxPath given'
        $run.Output | Should -Not -Match '- Client repo:'
    }
}
