# Run by ci.yml (job "Script tests") on Linux and Windows.
BeforeAll {
    . (Join-Path $PSScriptRoot 'Stop-QueuedMacosBuild.ps1')
    . (Join-Path $PSScriptRoot 'PublishGate.ps1')
    $script:Workflows = (Resolve-Path (Join-Path $PSScriptRoot '..' 'workflows')).Path
    $script:Macos = (Get-Content -Raw (Join-Path $script:Workflows 'macos.yml')) -replace "`r", ''
    $script:Queued = [DateTimeOffset]'2026-12-01T12:00:00Z'

    # A clock that only moves when the guard sleeps, and a job whose status depends on it.
    function Invoke-Guard {
        param([Nullable[int]]$StartsAfter, [int]$GuardStartsAfter = 0, [switch]$Unreadable)
        $state = @{ Now = $script:Queued.AddSeconds($GuardStartsAfter); Cancelled = 0 }
        $result = Wait-QueuedJobStart -Now { $state.Now } -Sleep { param($s) $state.Now = $state.Now.AddSeconds($s) } -Cancel { $state.Cancelled++ } -GetJob {
            if ($Unreadable) { throw 'api down' }
            $started = $null -ne $StartsAfter -and $state.Now -ge $script:Queued.AddSeconds($StartsAfter)
            [pscustomobject]@{ status = $(if ($started) { 'in_progress' } else { 'queued' }); created_at = $script:Queued.ToString('o') }
        }
        [pscustomobject]@{ Result = $result; Cancelled = $state.Cancelled; Seconds = ($state.Now - $script:Queued).TotalSeconds }
    }
}

Describe 'Wait-QueuedJobStart' {
    It 'leaves a job that starts within the minute alone' {
        # Arrange
        $startsAfter = 45

        # Act
        $run = Invoke-Guard -StartsAfter $startsAfter

        # Assert
        $run.Result | Should -Be 'started'
        $run.Cancelled | Should -Be 0
    }

    It 'cancels once, at a minute, when the job never starts' {
        # Arrange
        $never = $null

        # Act
        $run = Invoke-Guard -StartsAfter $never

        # Assert
        $run.Result | Should -Be 'cancelled'
        $run.Cancelled | Should -Be 1
        $run.Seconds | Should -Be 60
    }

    It 'counts from when the job was queued, so a late guard does not give it another minute' {
        # Arrange
        $guardStartsAfter = 90

        # Act
        $run = Invoke-Guard -StartsAfter $null -GuardStartsAfter $guardStartsAfter

        # Assert
        $run.Result | Should -Be 'cancelled'
        $run.Seconds | Should -Be 90
    }

    It 'cancels nothing when it cannot read the job' {
        # Arrange
        $unreadable = $true

        # Act
        $run = Invoke-Guard -Unreadable:$unreadable

        # Assert
        $run.Result | Should -Be 'unknown'
        $run.Cancelled | Should -Be 0
    }
}

Describe 'macos.yml' {
    It 'holds only the macOS build and its guard, so no required job can be cancelled' {
        # Arrange
        $required = Get-RequiredCiJobNames

        # Act
        $jobs = @([regex]::Matches(($script:Macos -split '(?m)^jobs:\n')[1], '(?m)^  ([a-z-]+):$') | ForEach-Object { $_.Groups[1].Value })
        $names = @([regex]::Matches($script:Macos, '(?m)^    name: (.+)$') | ForEach-Object { $_.Groups[1].Value })

        # Assert
        $jobs | Should -Be @('queue-limit', 'build-and-test-macos')
        $names | Where-Object { $required -contains $_ } | Should -BeNullOrEmpty
    }

    It 'guards the job by the name it really has, with a 60 s limit and permission to cancel only there' {
        # Arrange
        $name = 'Build + Test (macos-latest)'

        # Act
        $guard = [regex]::Match($script:Macos, '(?ms)^  queue-limit:\n(.*?)(?=^  build-and-test-macos:)').Groups[1].Value

        # Assert
        $script:Macos.Contains("`n    name: $name`n") | Should -BeTrue
        $guard | Should -Match ([regex]::Escape("-JobName '$name' -LimitSeconds 60"))
        $guard | Should -Match '(?m)^      actions: write$'
        $guard | Should -Not -Match '(?m)^    needs:'
        @([regex]::Matches($script:Macos, 'actions: write')).Count | Should -Be 1
    }

    It 'is all there is of macOS: nothing required waits for it' {
        # Arrange
        $ci = Get-Content -Raw (Join-Path $script:Workflows 'ci.yml')

        # Act
        $mentions = [regex]::Matches($ci, '(?mi)^\s*(runs-on: macos|needs:.*macos)')

        # Assert
        $mentions.Count | Should -Be 0
    }
}
