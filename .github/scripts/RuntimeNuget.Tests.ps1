BeforeAll {
    . (Join-Path $PSScriptRoot 'RuntimeNuget.ps1')

    function New-FixtureDeps {
        param([string]$Dir)
        $deps = @{
            targets   = @{
                '.NETCoreApp,Version=v11.0/win-x64' = @{
                    'VardyParty.LocalService.V1/0.1.5' = @{
                        runtime = @{ 'lib/net11.0/VardyParty.LocalService.V1.dll' = @{} }
                    }
                    'Microsoft.Playwright/1.58.0'     = @{
                        runtime = @{ 'lib/net11.0/Microsoft.Playwright.dll' = @{} }
                    }
                }
            }
            libraries = @{
                'VardyParty.LocalService/1.1.30'    = @{ type = 'project' }
                'VardyParty.LocalService.V1/0.1.5'  = @{ type = 'package' }
                'Microsoft.Playwright/1.58.0'       = @{ type = 'package' }
            }
        }
        $path = Join-Path $Dir 'VardyParty.LocalService.deps.json'
        $deps | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
        return $path
    }

    function Get-ZipEntryText {
        param(
            [Parameter(Mandatory)][IO.Compression.ZipArchive]$Zip,
            [Parameter(Mandatory)][string]$EntryName
        )
        $entry = $Zip.GetEntry($EntryName)
        $entry | Should -Not -BeNullOrEmpty -Because "nupkg must contain '$EntryName'"
        $stream = $entry.Open()
        try {
            $reader = New-Object IO.StreamReader($stream)
            try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
        }
        finally { $stream.Dispose() }
    }

    function New-MinimalPublishDir {
        param(
            [Parameter(Mandatory)][string]$Dir,
            [string]$Version = '1.1.32'
        )
        $deps = @{
            targets   = @{
                '.NETCoreApp,Version=v11.0/win-x64' = @{
                    "VardyParty.LocalService/$Version" = @{
                        runtime = @{ 'VardyParty.LocalService.dll' = @{} }
                    }
                }
            }
            libraries = @{
                "VardyParty.LocalService/$Version" = @{ type = 'project' }
            }
        }
        $deps | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Dir 'VardyParty.LocalService.deps.json') -Encoding utf8
        [IO.File]::WriteAllBytes((Join-Path $Dir 'VardyParty.LocalService.dll'), [byte[]](1, 2, 3))
    }
}

Describe 'Plugins stay out of the public runtime nupkg' {
    It 'lists only VardyParty.LocalService package references' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        try {
            $path = New-FixtureDeps $dir
            $packages = @(Get-PluginPackages -DepsPath $path)
            $packages.Id | Should -Be @('VardyParty.LocalService.V1')
            $packages.Version | Should -Be @('0.1.5')
        }
        finally { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    It 'removes the plugin DLL and packs a nupkg without it' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = $null
        try {
            New-FixtureDeps $dir | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $dir 'VardyParty.LocalService.dll'), [byte[]](1, 2, 3))
            [IO.File]::WriteAllBytes((Join-Path $dir 'VardyParty.LocalService.V1.dll'), [byte[]](9, 9))
            [IO.File]::WriteAllBytes((Join-Path $dir 'VardyParty.LocalService.V1.pdb'), [byte[]](8))
            [IO.File]::WriteAllBytes((Join-Path $dir 'Microsoft.Playwright.dll'), [byte[]](4))

            $removed = @(Remove-PluginAssemblies -PublishDir $dir)
            $removed | Should -Contain 'VardyParty.LocalService.V1.dll'
            Test-Path (Join-Path $dir 'VardyParty.LocalService.V1.dll') | Should -BeFalse
            Test-Path (Join-Path $dir 'VardyParty.LocalService.V1.pdb') | Should -BeFalse
            Test-Path (Join-Path $dir 'VardyParty.LocalService.dll') | Should -BeTrue
            Test-Path (Join-Path $dir 'Microsoft.Playwright.dll') | Should -BeTrue

            $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("host-" + [guid]::NewGuid().ToString('n') + '.nupkg')
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.win-x64' -Version '1.1.30' -OutputPath $nupkg

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
            try {
                $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
                $readmeText = Get-ZipEntryText -Zip $zip -EntryName 'README.md'
                $nuspecText = Get-ZipEntryText -Zip $zip -EntryName 'VardyParty.LocalService.Runtime.win-x64.nuspec'
            }
            finally { $zip.Dispose() }
            $names | Should -Contain 'tools/publish/VardyParty.LocalService.dll'
            $names | Should -Not -Contain 'tools/publish/VardyParty.LocalService.V1.dll'
            $names | Should -Contain 'README.md'
            $readmeText | Should -Match '\*\*Version:\*\* 1\.1\.30'
            $readmeText | Should -Match 'Not an end-user installer'
            $readmeText | Should -Not -Match 'install-service-windows'
            $nuspecText | Should -Match '<readme>README\.md</readme>'

            $restored = Join-Path $dir 'restored'
            Expand-RuntimeNupkg -Nupkg $nupkg -Destination $restored
            Test-Path (Join-Path $restored 'VardyParty.LocalService.dll') | Should -BeTrue
            Test-Path (Join-Path $restored 'VardyParty.LocalService.V1.dll') | Should -BeFalse

            $plugin = Join-Path $dir 'plugin.nupkg'
            $pluginZip = [IO.Compression.ZipFile]::Open($plugin, [IO.Compression.ZipArchiveMode]::Create)
            try {
                $entry = $pluginZip.CreateEntry('lib/net11.0/VardyParty.LocalService.V1.dll')
                $stream = $entry.Open()
                try { $stream.Write([byte[]](9, 9), 0, 2) } finally { $stream.Dispose() }
            }
            finally { $pluginZip.Dispose() }

            Add-PluginAssemblies -PublishDir $restored -PluginNupkg $plugin -AssemblyNames @('VardyParty.LocalService.V1.dll')
            [IO.File]::ReadAllBytes((Join-Path $restored 'VardyParty.LocalService.V1.dll')) | Should -Be @([byte]9, [byte]9)
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            if ($nupkg) { Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue }
        }
    }
}

Describe 'Runtime package README' {
    It 'embeds version and changelog without install steps' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = $null
        $changelog = Join-Path $dir 'changelog.md'
        try {
            New-MinimalPublishDir -Dir $dir -Version '1.1.32'
            Set-Content -LiteralPath $changelog -Value "## Changelog`r`n`r`n- **1.1.32** — Package README only." -Encoding utf8

            $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("readme-" + [guid]::NewGuid().ToString('n') + '.nupkg')
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.linux-x64' -Version '1.1.32' -OutputPath $nupkg -ChangelogPath $changelog

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
            try {
                $text = Get-ZipEntryText -Zip $zip -EntryName 'README.md'
            }
            finally { $zip.Dispose() }

            $text | Should -Match '# VardyParty\.LocalService\.Runtime\.linux-x64'
            $text | Should -Match '\*\*Version:\*\* 1\.1\.32'
            $text | Should -Match 'RID .linux-x64.'
            $text | Should -Match 'Consume into an installer'
            $text | Should -Match 'tools/publish/'
            $text | Should -Match '## Changelog'
            $text | Should -Match '1\.1\.32'
            $text | Should -Not -Match 'Install as a background service'
            $text | Should -Not -Match 'install-service-windows'
            $text | Should -Not -Match 'dotnet add package'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            if ($nupkg) { Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue }
        }
    }

    It 'resolves packaging/RUNTIME_CHANGELOG.md when ChangelogPath is omitted' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = $null
        try {
            New-MinimalPublishDir -Dir $dir -Version '1.1.32'

            $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("readme-default-" + [guid]::NewGuid().ToString('n') + '.nupkg')
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.osx-x64' -Version '1.1.32' -OutputPath $nupkg

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
            try {
                $text = Get-ZipEntryText -Zip $zip -EntryName 'README.md'
            }
            finally { $zip.Dispose() }

            $text | Should -Match 'Package README: consume-into-installer guidance \+ changelog'
            $text | Should -Match '\*\*1\.2\.2\*\*'
            $text | Should -Match '\*\*1\.2\.1\*\*'
            $text | Should -Match '\*\*1\.2\.0\*\*'
            $text | Should -Match '\*\*1\.1\.34\*\*'
            $text | Should -Match '\*\*1\.1\.33\*\*'
            $text | Should -Match '\*\*1\.1\.32\*\*'
            $text | Should -Not -Match '\*\*Unreleased\*\*'
            $text | Should -Match '\*\*1\.1\.31\*\*'
            $text | Should -Match 'M3U8-resolver release'
            $text | Should -Match 'Consume into an installer'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            if ($nupkg) { Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue }
        }
    }

    It 'throws when an explicit ChangelogPath is missing' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = $null
        try {
            New-MinimalPublishDir -Dir $dir -Version '1.1.32'
            $missing = Join-Path $dir 'does-not-exist.md'
            $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("readme-missing-" + [guid]::NewGuid().ToString('n') + '.nupkg')
            {
                New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.linux-x64' -Version '1.1.32' -OutputPath $nupkg -ChangelogPath $missing
            } | Should -Throw -ExpectedMessage '*Runtime changelog not found*'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            if ($nupkg -and (Test-Path -LiteralPath $nupkg)) {
                Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

Describe 'A publish with no plugin packages' {
    It 'removes nothing and packs the host DLL' {
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = $null
        try {
            New-MinimalPublishDir -Dir $dir -Version '1.1.30'

            $removed = @(Remove-PluginAssemblies -PublishDir $dir)
            $removed | Should -BeNullOrEmpty
            Test-Path (Join-Path $dir 'VardyParty.LocalService.dll') | Should -BeTrue

            $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("host-" + [guid]::NewGuid().ToString('n') + '.nupkg')
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.win-x64' -Version '1.1.30' -OutputPath $nupkg

            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
            try {
                $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
            }
            finally { $zip.Dispose() }
            $names | Should -Contain 'tools/publish/VardyParty.LocalService.dll'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            if ($nupkg) { Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue }
        }
    }
}

Describe 'The Playwright driver stays in the runtime nupkg' {
    BeforeAll {
        function New-PlaywrightPublishDir {
            param([Parameter(Mandatory)][string]$Dir, [string]$NodeFolder = 'linux-x64')
            New-MinimalPublishDir -Dir $Dir -Version '1.2.1'
            $node = Join-Path $Dir ".playwright/node/$NodeFolder"
            New-Item -ItemType Directory -Force -Path $node | Out-Null
            New-Item -ItemType Directory -Force -Path (Join-Path $Dir '.playwright/package') | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $node 'node'), [byte[]](7, 7))
            [IO.File]::WriteAllBytes((Join-Path $Dir '.playwright/package/cli.js'), [byte[]](6))
        }

        function Get-NupkgEntryNames {
            param([Parameter(Mandatory)][string]$Nupkg)
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip = [IO.Compression.ZipFile]::OpenRead($Nupkg)
            try { return @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') }) }
            finally { $zip.Dispose() }
        }
    }

    It 'packs the dot-prefixed .playwright folder and restores it' {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("host-" + [guid]::NewGuid().ToString('n') + '.nupkg')
        try {
            New-PlaywrightPublishDir -Dir $dir

            # Act
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.linux-x64' -Version '1.2.1' -OutputPath $nupkg -RequirePlaywrightDriver
            $names = Get-NupkgEntryNames -Nupkg $nupkg
            $restored = Join-Path $dir 'restored'
            Expand-RuntimeNupkg -Nupkg $nupkg -Destination $restored

            # Assert
            $names | Should -Contain 'tools/publish/.playwright/node/linux-x64/node'
            $names | Should -Contain 'tools/publish/.playwright/package/cli.js'
            Test-Path -LiteralPath (Join-Path $restored '.playwright/node/linux-x64/node') | Should -BeTrue
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue
        }
    }

    It 'refuses to pack when the publish output has no Playwright driver' {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("host-" + [guid]::NewGuid().ToString('n') + '.nupkg')
        try {
            New-MinimalPublishDir -Dir $dir -Version '1.2.1'

            # Act
            $pack = { New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.linux-x64' -Version '1.2.1' -OutputPath $nupkg -RequirePlaywrightDriver }

            # Assert
            $pack | Should -Throw '*Playwright driver*'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue
        }
    }

    It 'names only <Missing> when <Case>' -ForEach @(
        @{ Case = 'package/cli.js is the only missing file'; Remove = '.playwright/package/cli.js'; Missing = '.playwright/package/cli.js'; NotMissing = '.playwright/node/<platform>/node' }
        @{ Case = 'the node binary is the only missing file'; Remove = '.playwright/node/linux-x64/node'; Missing = '.playwright/node/<platform>/node'; NotMissing = '.playwright/package/cli.js' }
    ) {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        try {
            New-PlaywrightPublishDir -Dir $dir
            Remove-Item -LiteralPath (Join-Path $dir $Remove) -Force

            # Act
            $message = try { Assert-PublishHasPlaywrightDriver -PublishDir $dir; '' } catch { $_.Exception.Message }

            # Assert
            $message | Should -BeLike "*$Missing*"
            $message | Should -Not -BeLike "*$NotMissing*"
        }
        finally { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    It 'accepts the <NodeFile> binary under <NodeFolder>' -ForEach @(
        @{ NodeFolder = 'linux-x64'; NodeFile = 'node' }
        @{ NodeFolder = 'linux-arm64'; NodeFile = 'node' }
        @{ NodeFolder = 'win32_x64'; NodeFile = 'node.exe' }
    ) {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        try {
            New-PlaywrightPublishDir -Dir $dir -NodeFolder $NodeFolder
            if ($NodeFile -ne 'node') {
                Rename-Item -LiteralPath (Join-Path $dir ".playwright/node/$NodeFolder/node") -NewName $NodeFile
            }

            # Act
            $check = { Assert-PublishHasPlaywrightDriver -PublishDir $dir }

            # Assert
            $check | Should -Not -Throw
        }
        finally { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    It 'removes and detects a plugin DLL inside a dot-prefixed folder' {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        try {
            New-FixtureDeps $dir | Out-Null
            $hidden = Join-Path $dir '.sidecar/plugins'
            New-Item -ItemType Directory -Force -Path $hidden | Out-Null
            [IO.File]::WriteAllBytes((Join-Path $hidden 'VardyParty.LocalService.V1.dll'), [byte[]](9, 9))
            [IO.File]::WriteAllBytes((Join-Path $hidden 'VardyParty.LocalService.V1.pdb'), [byte[]](8))

            # Act
            $detected = try { Assert-PublishHasNoPlugins -PublishDir $dir; '' } catch { $_.Exception.Message }
            $removed = @(Remove-PluginAssemblies -PublishDir $dir)

            # Assert
            $detected | Should -BeLike '*.sidecar*VardyParty.LocalService.V1.dll*'
            $removed | Should -Contain 'VardyParty.LocalService.V1.dll'
            Test-Path -LiteralPath (Join-Path $hidden 'VardyParty.LocalService.V1.dll') | Should -BeFalse
            Test-Path -LiteralPath (Join-Path $hidden 'VardyParty.LocalService.V1.pdb') | Should -BeFalse
            { Assert-PublishHasNoPlugins -PublishDir $dir } | Should -Not -Throw
        }
        finally { Remove-Item -LiteralPath $dir -Recurse -Force }
    }

    It 'fails the pack check when a publish file is not in the nupkg' {
        # Arrange
        $dir = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('n'))
        New-Item -ItemType Directory -Path $dir | Out-Null
        $nupkg = Join-Path ([IO.Path]::GetTempPath()) ("host-" + [guid]::NewGuid().ToString('n') + '.nupkg')
        try {
            New-PlaywrightPublishDir -Dir $dir
            New-RuntimeNupkg -PublishDir $dir -PackageId 'VardyParty.LocalService.Runtime.linux-x64' -Version '1.2.1' -OutputPath $nupkg
            [IO.File]::WriteAllBytes((Join-Path $dir '.playwright/late.txt'), [byte[]](1))

            # Act
            $check = { Assert-NupkgHasPublishFiles -Nupkg $nupkg -PublishDir $dir }

            # Assert
            $check | Should -Throw '*.playwright/late.txt*'
        }
        finally {
            Remove-Item -LiteralPath $dir -Recurse -Force
            Remove-Item -LiteralPath $nupkg -Force -ErrorAction SilentlyContinue
        }
    }
}

Describe 'Assert-LocalServiceDispatch' {
    It 'accepts a local-service Actions run URL and a 40-hex SHA' {
        $sha = 'a' * 40
        Assert-LocalServiceDispatch "https://github.com/Vardy-Party/local-service/actions/runs/12" $sha | Should -BeTrue
    }

    It 'rejects a dispatch that points at another repository' {
        { Assert-LocalServiceDispatch 'https://github.com/Vardy-Party/M3U8-resolver/actions/runs/12' ('b' * 40) } | Should -Throw
    }
}
