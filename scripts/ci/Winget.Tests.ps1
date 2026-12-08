# Pester 5 tests for Winget.psm1 (the winget manifest the release workflow generates), run by the lint workflow:
# Invoke-Pester -Path scripts/ci
BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'Winget.psm1') -Force

    # The top-level "Key: value" lines of a manifest file (enough to check it without a YAML parser).
    function Read-TopLevel([string] $Path) {
        $values = [ordered]@{}
        foreach ($line in [IO.File]::ReadAllLines($Path)) {
            if ($line -match '^(?<key>[A-Za-z0-9]+): (?<value>.+)$') { $values[$Matches['key']] = $Matches['value'] }
        }
        $values
    }

    # The installer file's "- Architecture: ..." entries, each as its own "Key: value" table.
    function Read-Installers([string] $Path) {
        $entries = @()
        $current = $null
        foreach ($line in [IO.File]::ReadAllLines($Path)) {
            if ($line -match '^- (?<key>[A-Za-z0-9]+): (?<value>.+)$') {
                $current = [ordered]@{ $Matches['key'] = $Matches['value'] }
                $entries += $current
            }
            elseif ($current -and $line -match '^ {2}(?<key>[A-Za-z0-9]+): (?<value>.+)$') { $current[$Matches['key']] = $Matches['value'] }
            elseif ($current -and $line -match '^ {2}- (?<key>[A-Za-z0-9]+): (?<value>.+)$') { $current["Entry$($Matches['key'])"] = $Matches['value'] }
            elseif ($line -notmatch '^ ') { $current = $null }
        }
        , $entries
    }

    $script:X64 = [pscustomobject]@{
        Architecture = 'x64'
        Sha256       = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa'
        ProductCode  = '{11111111-2222-3333-4444-555555555555}'
        UpgradeCode  = '{E970EC77-6EBD-4694-A559-96D183BED02F}'
    }
    $script:Arm64 = [pscustomobject]@{
        Architecture = 'arm64'
        Sha256       = 'BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB'
        ProductCode  = '{66666666-7777-8888-9999-000000000000}'
        UpgradeCode  = '{E970EC77-6EBD-4694-A559-96D183BED02F}'
    }
}

Describe 'New-WingetManifest' {
    BeforeEach {
        $directory = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid())
    }
    AfterEach {
        if (Test-Path -LiteralPath $directory) { Remove-Item -LiteralPath $directory -Recurse -Force }
    }

    It "writes the three files of a multi-file manifest where winget-pkgs keeps them" {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory

        $folder | Should -Be (Join-Path $directory 'manifests/e/EkinBarisC/ShadowBackup/1.2.3')
        @(Get-ChildItem -LiteralPath $folder -File | ForEach-Object Name | Sort-Object) | Should -Be @(
            'EkinBarisC.ShadowBackup.installer.yaml'
            'EkinBarisC.ShadowBackup.locale.en-US.yaml'
            'EkinBarisC.ShadowBackup.yaml'
        )
    }

    It 'names the package, its version and its default locale in the version file' {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory

        $version = Read-TopLevel (Join-Path $folder 'EkinBarisC.ShadowBackup.yaml')
        $version.PackageIdentifier | Should -BeExactly 'EkinBarisC.ShadowBackup'
        $version.PackageVersion | Should -BeExactly '1.2.3'
        $version.DefaultLocale | Should -BeExactly 'en-US'
        $version.ManifestType | Should -BeExactly 'version'
        $version.ManifestVersion | Should -BeExactly '1.10.0'
    }

    It 'installs the MSI machine-wide, elevating itself, and upgrades by installing over the old version' {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory

        $installer = Read-TopLevel (Join-Path $folder 'EkinBarisC.ShadowBackup.installer.yaml')
        $installer.PackageIdentifier | Should -BeExactly 'EkinBarisC.ShadowBackup'
        $installer.PackageVersion | Should -BeExactly '1.2.3'
        $installer.InstallerType | Should -BeExactly 'wix'
        $installer.Scope | Should -BeExactly 'machine'
        $installer.UpgradeBehavior | Should -BeExactly 'install'
        $installer.ElevationRequirement | Should -BeExactly 'elevatesSelf'
        # The MSI's launch condition: Windows 10 2004 or later.
        $installer.MinimumOSVersion | Should -BeExactly '10.0.19041.0'
        $installer.ManifestType | Should -BeExactly 'installer'
        $installer.ManifestVersion | Should -BeExactly '1.10.0'
    }

    It "lists one installer per architecture: the release's MSI, its SHA-256 and its ProductCode" {
        $folder = New-WingetManifest -Version '1.0.0-rc.1' -Tag 'v1.0.0-rc.1' -Installer $X64, $Arm64 -OutputDirectory $directory

        $installers = Read-Installers (Join-Path $folder 'EkinBarisC.ShadowBackup.installer.yaml')
        $installers.Count | Should -Be 2
        $installers[0].Architecture | Should -BeExactly 'x64'
        $installers[0].InstallerUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup/releases/download/v1.0.0-rc.1/ShadowBackup-1.0.0-rc.1-x64.msi'
        $installers[0].InstallerSha256 | Should -BeExactly ('A' * 64)
        $installers[0].ProductCode | Should -BeExactly "'{11111111-2222-3333-4444-555555555555}'"
        $installers[0].EntryUpgradeCode | Should -BeExactly "'{E970EC77-6EBD-4694-A559-96D183BED02F}'"
        $installers[1].Architecture | Should -BeExactly 'arm64'
        $installers[1].InstallerUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup/releases/download/v1.0.0-rc.1/ShadowBackup-1.0.0-rc.1-arm64.msi'
        $installers[1].InstallerSha256 | Should -BeExactly ('B' * 64)
        $installers[1].ProductCode | Should -BeExactly "'{66666666-7777-8888-9999-000000000000}'"
    }

    It 'lists the installers in a fixed order (x64, then arm64) whatever order they are given in' {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $Arm64, $X64 -OutputDirectory $directory

        $installers = Read-Installers (Join-Path $folder 'EkinBarisC.ShadowBackup.installer.yaml')
        @($installers | ForEach-Object { $_.Architecture }) | Should -Be @('x64', 'arm64')
    }

    It "describes the package with the MSI's publisher, the MIT license and the release's notes" {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory

        $locale = Read-TopLevel (Join-Path $folder 'EkinBarisC.ShadowBackup.locale.en-US.yaml')
        $locale.PackageIdentifier | Should -BeExactly 'EkinBarisC.ShadowBackup'
        $locale.PackageVersion | Should -BeExactly '1.2.3'
        $locale.PackageLocale | Should -BeExactly 'en-US'
        # Settings > Apps shows the MSI's Manufacturer as the publisher; winget matches installed apps on it.
        $locale.Publisher | Should -BeExactly 'Ekin Barış Çakır'
        $locale.PackageName | Should -BeExactly 'Shadow Backup'
        $locale.License | Should -BeExactly 'MIT'
        $locale.LicenseUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup/blob/v1.2.3/LICENSE'
        $locale.PackageUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup'
        # The privacy statement of the tagged release (what the update check sends; no telemetry).
        $locale.PrivacyUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup/blob/v1.2.3/PRIVACY.md'
        $locale.ReleaseNotesUrl | Should -BeExactly 'https://github.com/EkinBarisC/shadow-backup/releases/tag/v1.2.3'
        $locale.ShortDescription | Should -Not -BeNullOrEmpty
        $locale.ManifestType | Should -BeExactly 'defaultLocale'
        $locale.ManifestVersion | Should -BeExactly '1.10.0'
    }

    It 'writes UTF-8 without a byte order mark, with LF line endings and a schema comment first' {
        $folder = New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory

        foreach ($file in Get-ChildItem -LiteralPath $folder -File) {
            $bytes = [IO.File]::ReadAllBytes($file.FullName)
            $bytes[0..2] | Should -Not -Be @(0xEF, 0xBB, 0xBF)
            $text = [Text.Encoding]::UTF8.GetString($bytes)
            $text | Should -Not -Match "`r"
            $text | Should -Match '^# yaml-language-server: \$schema=https://aka\.ms/winget-manifest\.(version|installer|defaultLocale)\.1\.10\.0\.schema\.json\n'
            $text | Should -Match '\n$'
        }
    }

    It 'refuses a version that does not match the tag' {
        { New-WingetManifest -Version '1.2.4' -Tag 'v1.2.3' -Installer $X64, $Arm64 -OutputDirectory $directory } |
            Should -Throw '*tag*'
    }

    It 'refuses an installer list without exactly one x64 and one arm64 MSI' -ForEach @(
        @{ Case = 'x64 only'; Installers = { , @($X64) } }
        @{ Case = 'x64 twice'; Installers = { , @($X64, $X64) } }
        @{ Case = 'an x86 MSI'; Installers = { , @($X64, $Arm64, [pscustomobject]@{ Architecture = 'x86'; Sha256 = 'a' * 64; ProductCode = $X64.ProductCode; UpgradeCode = $X64.UpgradeCode }) } }
    ) {
        $list = & $Installers
        { New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $list -OutputDirectory $directory } |
            Should -Throw '*x64*arm64*'
    }

    It 'refuses an installer whose <Field> is <Value>' -ForEach @(
        @{ Field = 'Sha256'; Value = 'abc' }
        @{ Field = 'Sha256'; Value = 'g' * 64 }
        @{ Field = 'ProductCode'; Value = '11111111-2222-3333-4444-555555555555' }
        @{ Field = 'ProductCode'; Value = '' }
        @{ Field = 'UpgradeCode'; Value = '{not-a-guid}' }
    ) {
        $bad = $X64.PSObject.Copy()
        $bad.$Field = $Value
        { New-WingetManifest -Version '1.2.3' -Tag 'v1.2.3' -Installer $bad, $Arm64 -OutputDirectory $directory } |
            Should -Throw "*$Field*"
    }
}

Describe 'Get-MsiProperty' -Skip:(-not $IsWindows) {
    BeforeAll {
        # A database with nothing but a Property table: enough for the Windows Installer to open and query it.
        # Made in a child process, whose exit closes the database: the test then sees only what Get-MsiProperty holds.
        $script:Msi = Join-Path ([IO.Path]::GetTempPath()) "$([guid]::NewGuid()).msi"
        $make = {
            param($Path)
            $installer = New-Object -ComObject WindowsInstaller.Installer
            $database = $installer.OpenDatabase($Path, 3)
            foreach ($sql in @(
                    'CREATE TABLE `Property` (`Property` CHAR(72) NOT NULL, `Value` LONGCHAR NOT NULL LOCALIZABLE PRIMARY KEY `Property`)'
                    "INSERT INTO ``Property`` (``Property``, ``Value``) VALUES ('ProductCode', '{11111111-2222-3333-4444-555555555555}')"
                    "INSERT INTO ``Property`` (``Property``, ``Value``) VALUES ('UpgradeCode', '{E970EC77-6EBD-4694-A559-96D183BED02F}')"
                )) {
                $view = $database.OpenView($sql); $view.Execute(); $view.Close()
            }
            $database.Commit()
        }
        & (Get-Command pwsh).Source -NoProfile -NonInteractive -Command $make -args $Msi
        if ($LASTEXITCODE) { throw "Could not make the test MSI (exit code $LASTEXITCODE)." }
    }
    AfterAll {
        Remove-Item -LiteralPath $Msi -Force -ErrorAction SilentlyContinue
    }

    It "reads the MSI's ProductCode and UpgradeCode" {
        Get-MsiProperty -Path $Msi -Name ProductCode | Should -BeExactly '{11111111-2222-3333-4444-555555555555}'
        Get-MsiProperty -Path $Msi -Name UpgradeCode | Should -BeExactly '{E970EC77-6EBD-4694-A559-96D183BED02F}'
    }

    It 'refuses a property the MSI does not have' {
        { Get-MsiProperty -Path $Msi -Name NoSuchProperty } | Should -Throw '*NoSuchProperty*'
    }

    It 'leaves the MSI free to be moved or deleted' {
        $null = Get-MsiProperty -Path $Msi -Name ProductCode
        $moved = "$Msi.moved"
        Move-Item -LiteralPath $Msi -Destination $moved
        Move-Item -LiteralPath $moved -Destination $Msi
    }
}

Describe 'Install-WinGetIfMissing' {
    BeforeAll {
        # Stand-ins for the commands of the gallery modules, which the test machine need not have: the mocks replace them.
        function global:Repair-WinGetPackageManager { param([switch] $AllUsers, [switch] $Force, [switch] $Latest, [string] $Version) }
        if (-not (Get-Command Install-PSResource -ErrorAction SilentlyContinue)) {
            function global:Install-PSResource {
                param([string[]] $Name, [string] $Version, [string[]] $Repository, [switch] $TrustRepository, [string] $Scope, [switch] $Quiet)
            }
        }
    }
    AfterAll {
        Remove-Item function:global:Repair-WinGetPackageManager -ErrorAction SilentlyContinue
        Remove-Item function:global:Install-PSResource -ErrorAction SilentlyContinue
    }

    BeforeEach {
        Mock -ModuleName Winget Install-PSResource { }
        Mock -ModuleName Winget Import-Module { } -ParameterFilter { $Name -eq 'Microsoft.WinGet.Client' }
        Mock -ModuleName Winget Repair-WinGetPackageManager { }
    }

    It 'installs nothing on a machine that has winget' {
        Mock -ModuleName Winget Test-WinGet { $true }

        Install-WinGetIfMissing | Should -BeFalse

        Should -Invoke -ModuleName Winget Install-PSResource -Times 0 -Exactly
        Should -Invoke -ModuleName Winget Repair-WinGetPackageManager -Times 0 -Exactly
    }

    It 'installs exactly one pinned version of Microsoft.WinGet.Client from the PowerShell Gallery, and its own winget' {
        Mock -ModuleName Winget Test-WinGet { $false }

        Install-WinGetIfMissing | Should -BeTrue

        Should -Invoke -ModuleName Winget Install-PSResource -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'Microsoft.WinGet.Client' -and $Version -match '^\[\d+\.\d+\.\d+\]$' -and $Repository -eq 'PSGallery'
        }
        Should -Invoke -ModuleName Winget Import-Module -Times 1 -Exactly -ParameterFilter {
            $Name -eq 'Microsoft.WinGet.Client' -and $RequiredVersion
        }
        # Without -Latest: the winget of the module's version, not whatever is newest.
        Should -Invoke -ModuleName Winget Repair-WinGetPackageManager -Times 1 -Exactly -ParameterFilter { -not $Latest -and -not $Version }
    }
}
