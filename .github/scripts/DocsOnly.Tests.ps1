# Run by ci.yml (job "Script tests") on Linux and Windows.
BeforeAll {
    . (Join-Path $PSScriptRoot 'DocsOnly.ps1')
    $script:Root = (Resolve-Path (Join-Path $PSScriptRoot '..' '..')).Path
    $script:Ci = (Get-Content -Raw (Join-Path $script:Root '.github' 'workflows' 'ci.yml')) -replace "`r", ''
}

Describe 'Test-DocumentationPath' {
    It 'treats <Path> as documentation: <Expected>' -ForEach @(
        @{ Path = 'README.md'; Expected = $true }
        @{ Path = 'docs/V2_CHROME.MD'; Expected = $true }
        @{ Path = 'packaging/RUNTIME_CHANGELOG.md'; Expected = $false }
        @{ Path = 'VardyParty.LocalService.Client.md'; Expected = $false }
        @{ Path = 'VardyParty.LocalService/Program.cs'; Expected = $false }
        @{ Path = 'docs/appsettings.json'; Expected = $false }
        @{ Path = '.github/workflows/ci.yml'; Expected = $false }
        @{ Path = 'LICENSE'; Expected = $false }
    ) {
        # Arrange
        $candidate = $Path

        # Act
        $result = Test-DocumentationPath -Path $candidate

        # Assert
        $result | Should -Be $Expected
    }
}

Describe 'Test-DocumentationOnlyChange' {
    It 'needs every changed file to be documentation' {
        # Arrange
        $docs = @('README.md', 'docs/BOOTSTRAPPER.md')
        $mixed = @('README.md', 'scripts/build-local-release.ps1')

        # Act
        $onlyDocs = Test-DocumentationOnlyChange -Paths $docs
        $withCode = Test-DocumentationOnlyChange -Paths $mixed
        $nothing = Test-DocumentationOnlyChange -Paths @()

        # Assert
        $onlyDocs | Should -BeTrue
        $withCode | Should -BeFalse
        $nothing | Should -BeFalse
    }
}

Describe 'DocsOnly.ps1 against a real merge commit' {
    BeforeAll {
        function New-PullRequestCheckout([scriptblock]$Change) {
            $repo = Join-Path ([System.IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory $repo | Out-Null
            $git = { git -C $repo -c user.name=t -c user.email=t@example.test -c core.autocrlf=false @args | Out-Null }
            & $git init -q -b main
            Set-Content (Join-Path $repo 'code.cs') 'class A {}'
            Set-Content (Join-Path $repo 'README.md') 'one'
            & $git add -A
            & $git commit -q -m base
            & $git checkout -q -b pr
            & $Change $repo
            & $git add -A
            & $git commit -q -m change
            & $git checkout -q main
            & $git merge -q --no-ff pr -m merge
            return $repo
        }

        function Invoke-Detection([string]$Repo, [string]$EventName, [string]$BaseRef) {
            $output = Join-Path $Repo '.git' 'gh-output'
            $previous = $env:GITHUB_OUTPUT
            $env:GITHUB_OUTPUT = $output
            try {
                & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'DocsOnly.ps1') -EventName $EventName -BaseRef $BaseRef -RepositoryRoot $Repo | Out-Null
            }
            finally {
                $env:GITHUB_OUTPUT = $previous
            }

            return (Get-Content $output -Raw).Trim()
        }
    }

    It 'builds a documentation change whose pull request does not target main' {
        # Arrange
        $repo = New-PullRequestCheckout { param($r) Set-Content (Join-Path $r 'README.md') 'two' }

        # Act
        $result = Invoke-Detection $repo 'pull_request' 'release'

        # Assert
        $result | Should -Be 'docs_only=false'
        Remove-Item -Recurse -Force $repo
    }

    It 'says <Expected> for <Name> on <EventName>' -ForEach @(
        @{ Name = 'a documentation change'; EventName = 'pull_request'; Expected = 'docs_only=true'; Change = { param($r) Set-Content (Join-Path $r 'README.md') 'two' } }
        @{ Name = 'a documentation change'; EventName = 'push'; Expected = 'docs_only=false'; Change = { param($r) Set-Content (Join-Path $r 'README.md') 'two' } }
        @{ Name = 'a code change'; EventName = 'pull_request'; Expected = 'docs_only=false'; Change = { param($r) Set-Content (Join-Path $r 'code.cs') 'class B {}' } }
        @{ Name = 'code renamed to markdown'; EventName = 'pull_request'; Expected = 'docs_only=false'; Change = { param($r) Move-Item (Join-Path $r 'code.cs') (Join-Path $r 'code.md') } }
    ) {
        # Arrange
        $repo = New-PullRequestCheckout $Change

        # Act
        $result = Invoke-Detection $repo $EventName 'main'

        # Assert
        $result | Should -Be $Expected
        Remove-Item -Recurse -Force $repo
    }
}

Describe 'ci.yml' {
    It 'skips at step level: every step of <Job> after the detection is conditional on it' -ForEach @(
        @{ Job = 'build-and-test' }
        @{ Job = 'build-and-test-macos'; Workflow = 'macos.yml' }
        @{ Job = 'script-tests' }
        @{ Job = 'snap-e2e' }
        @{ Job = 'pack-shared-nugets' }
    ) {
        # Arrange
        $yaml = $script:Ci
        if ($Workflow) {
            $yaml = (Get-Content -Raw (Join-Path $script:Root '.github' 'workflows' $Workflow)) -replace "`r", ''
        }

        $body = [regex]::Match($yaml, "(?ms)^  $Job`:\n(.*?)(?=^  (#|[a-z])|\z)").Groups[1].Value
        $steps = @([regex]::Split($body, '(?m)^      - ') | Select-Object -Skip 1)
        $detect = 0..($steps.Count - 1) | Where-Object { $steps[$_] -match 'DocsOnly\.ps1' } | Select-Object -First 1

        # Act
        $unconditional = @($steps | Select-Object -Skip ($detect + 1) | Where-Object {
            $_ -notmatch "(?m)^        if: .*steps\.changes\.outputs\.docs_only != 'true'" -and $_ -notmatch '(?m)^        if: always\(\)'
        })

        # Assert
        $detect | Should -Not -BeNullOrEmpty
        $unconditional | Should -BeNullOrEmpty
        $body | Should -Match 'fetch-depth: (0|2)\n'
    }

    It 'compiles every project: it is in the solution or ci.yml builds it' {
        # Arrange
        $solution = Get-Content -Raw (Join-Path $script:Root 'VardyParty.LocalService.slnx')
        $projects = @(& git -C $script:Root ls-files '*.csproj')

        # Act
        $uncompiled = @($projects | Where-Object {
            -not $solution.Contains("`"$_`"") -and $script:Ci -notmatch "dotnet build $([regex]::Escape($_))"
        })

        # Assert
        $projects.Count | Should -BeGreaterThan 5
        $uncompiled | Should -BeNullOrEmpty
    }
}
