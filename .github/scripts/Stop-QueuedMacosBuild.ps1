# Cancels the macOS workflow run when its build job has not STARTED within the limit (local-service #72). GitHub has no queue
# timeout (timeout-minutes counts from the start) and cancels whole runs only, so macos.yml holds nothing but the macOS job and
# the Linux job that runs this. Dot-sourced by the tests; run with -Repository to guard the current run.
[CmdletBinding()]
param(
    [string]$Repository,
    [long]$RunId,
    [int]$RunAttempt = 1,
    [string]$JobName,
    [int]$LimitSeconds = 60
)

# Returns 'started', 'cancelled' or 'unknown'. Only a job that is seen still waiting is ever cancelled.
function Wait-QueuedJobStart {
    param(
        [Parameter(Mandatory)][scriptblock]$GetJob,   # -> the job (status, created_at) or $null
        [Parameter(Mandatory)][scriptblock]$Cancel,
        [scriptblock]$Now = { [DateTimeOffset]::UtcNow },
        [scriptblock]$Sleep = { param($seconds) Start-Sleep -Seconds $seconds },
        [int]$LimitSeconds = 60,
        [int]$PollSeconds = 5
    )

    $deadline = $null
    $giveUp = (& $Now).AddSeconds($LimitSeconds * 2)
    while ($true) {
        $job = $null
        try { $job = & $GetJob } catch { Write-Host "Could not read the job: $($_.Exception.Message)" }

        if ($job) {
            if ($job.status -in @('in_progress', 'completed')) {
                return 'started'
            }

            # Counted from when GitHub queued the job, not from when this guard got its own runner.
            if (-not $deadline) {
                $deadline = ([DateTimeOffset]$job.created_at).AddSeconds($LimitSeconds)
            }

            if ((& $Now) -ge $deadline) {
                Write-Host "::notice title=macOS build not started::No runner within $LimitSeconds s; cancelling this informational run."
                & $Cancel
                return 'cancelled'
            }
        }
        elseif ((& $Now) -ge $giveUp) {
            Write-Host '::warning::The macOS job could not be read; nothing is cancelled.'
            return 'unknown'
        }

        & $Sleep $PollSeconds
    }
}

if ($Repository) {
    $result = Wait-QueuedJobStart -LimitSeconds $LimitSeconds -GetJob {
        $json = gh api "repos/$Repository/actions/runs/$RunId/attempts/$RunAttempt/jobs"
        if ($LASTEXITCODE -ne 0) { throw 'gh api failed' }
        ($json | ConvertFrom-Json).jobs | Where-Object name -eq $JobName | Select-Object -First 1
    } -Cancel {
        gh api --method POST "repos/$Repository/actions/runs/$RunId/cancel" | Out-Null
        # A fork or bot run has a read-only token: the job then just waits, as before.
        if ($LASTEXITCODE -ne 0) { Write-Host '::warning::Could not cancel the run (read-only token?).' }
    }
    Write-Host "macOS job: $result"
    exit 0
}
