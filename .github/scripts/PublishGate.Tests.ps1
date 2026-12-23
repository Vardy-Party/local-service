# Invoke-Pester ./.github/scripts/PublishGate.Tests.ps1
# Also run by ci.yml (job "Script tests") on Linux and Windows.
BeforeAll {
    . (Join-Path $PSScriptRoot 'PublishGate.ps1')

    function New-Job([string]$Name, [string]$Conclusion = 'success') {
        [pscustomobject]@{ name = $Name; conclusion = $Conclusion }
    }

    function New-GreenJobs {
        @(
            (New-Job 'Build + Test (ubuntu-latest-amd64)'),
            (New-Job 'Build + Test (windows-latest)'),
            (New-Job 'Build + Test (ubuntu-24.04-arm)'),
            (New-Job 'Script tests (ubuntu-latest)'),
            (New-Job 'Script tests (windows-latest)'),
            (New-Job 'Pack shared NuGets (Client)'),
            (New-Job 'Build + Test (macos-latest)'),
            (New-Job 'macOS build gate')
        )
    }
}

Describe 'Test-RequiredCiJobsPassed' {
    It 'passes when every required job succeeded' {
        # Arrange
        $jobs = New-GreenJobs

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeTrue
        $result.Problems | Should -BeNullOrEmpty
    }

    It 'ignores a cancelled macOS job (runner capacity)' {
        # Arrange
        $jobs = (New-GreenJobs | Where-Object name -ne 'Build + Test (macos-latest)') + (New-Job 'Build + Test (macos-latest)' 'cancelled')

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeTrue
    }

    It 'ignores a failed macOS job and macOS gate' {
        # Arrange
        $jobs = (New-GreenJobs | Where-Object { $_.name -notmatch 'mac' }) + (New-Job 'Build + Test (macos-latest)' 'failure') + (New-Job 'macOS build gate' 'failure')

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeTrue
        $result.Problems | Should -BeNullOrEmpty
    }

    It 'ignores a missing macOS job and macOS gate' {
        # Arrange
        $jobs = New-GreenJobs | Where-Object { $_.name -notmatch 'mac' }

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeTrue
    }

    It 'does not let a green macOS job hide a missing required job' {
        # Arrange
        $jobs = New-GreenJobs | Where-Object name -ne 'Build + Test (ubuntu-24.04-arm)'

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeFalse
        $result.Missing | Should -Be @('Build + Test (ubuntu-24.04-arm)')
    }

    It 'fails when a required job failed' {
        # Arrange
        $jobs = (New-GreenJobs | Where-Object name -ne 'Build + Test (windows-latest)') + (New-Job 'Build + Test (windows-latest)' 'failure')

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeFalse
        $result.Problems | Should -Contain 'Build + Test (windows-latest): failure'
        $result.Failed | Should -Be @('Build + Test (windows-latest)')
        $result.Missing | Should -BeNullOrEmpty
    }

    It 'fails when a required job is cancelled or skipped' -ForEach @('cancelled', 'skipped', $null) {
        # Arrange
        $jobs = (New-GreenJobs | Where-Object name -ne 'Pack shared NuGets (Client)') + (New-Job 'Pack shared NuGets (Client)' $_)

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeFalse
    }

    It 'fails when a required job is absent' {
        # Arrange
        $jobs = New-GreenJobs | Where-Object name -ne 'Script tests (ubuntu-latest)'

        # Act
        $result = Test-RequiredCiJobsPassed -Jobs $jobs

        # Assert
        $result.Passed | Should -BeFalse
        $result.Problems | Should -Contain 'Script tests (ubuntu-latest): missing'
        $result.Missing | Should -Be @('Script tests (ubuntu-latest)')
        $result.Failed | Should -BeNullOrEmpty
    }

    It 'fails on an empty job list' {
        # Arrange / Act
        $result = Test-RequiredCiJobsPassed -Jobs @()

        # Assert
        $result.Passed | Should -BeFalse
        $result.Problems.Count | Should -Be 6
    }

    It 'requires exactly the six branch-protection contexts' {
        # Arrange / Act
        $required = Get-RequiredCiJobNames

        # Assert
        $required | Should -HaveCount 6
        $required | Should -Not -Contain 'Build + Test (macos-latest)'
    }
}

Describe 'Required CI job names' {
    # A renamed job in ci.yml would make the publish gate see it as missing and stop all
    # publishing. This ties the six names to the real workflow so the rename fails in review.
    It 'are all produced by a job in ci.yml' {
        # Arrange
        $ci = Join-Path $PSScriptRoot '..' 'workflows' 'ci.yml'

        # Act
        $produced = Get-CiJobNames -CiYamlPath $ci

        # Assert
        foreach ($name in Get-RequiredCiJobNames) {
            $produced | Should -Contain $name -Because "ci.yml must still produce the required job '$name'"
        }
    }

    It 'are not the informational macOS jobs' {
        # Arrange
        $ci = Join-Path $PSScriptRoot '..' 'workflows' 'ci.yml'

        # Act
        $produced = Get-CiJobNames -CiYamlPath $ci

        # Assert: macOS has its own workflow, and is deliberately not required.
        $produced | Should -Not -Contain 'Build + Test (macos-latest)'
        Get-RequiredCiJobNames | Should -Not -Contain 'Build + Test (macos-latest)'
        Get-RequiredCiJobNames | Should -Not -Contain 'macOS build gate'
    }
}
