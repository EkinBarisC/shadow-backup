<#
.SYNOPSIS
    The winget manifest of a release (.github/workflows/release.yml): the multi-file manifest that is submitted to
    microsoft/winget-pkgs by hand (CONTRIBUTING.md, Release checklist), and reading the MSI properties it needs.
#>

Set-StrictMode -Version Latest

# The release's asset names (Get-ReleaseAssetName): one rule for the MSIs the release uploads and the manifest's URLs.
Import-Module (Join-Path $PSScriptRoot 'Release.psm1')

$script:PackageIdentifier = 'EkinBarisC.ShadowBackup'
$script:Repository = 'https://github.com/EkinBarisC/shadow-backup'
$script:ManifestVersion = '1.10.0'
$script:Locale = 'en-US'
# The MSI's Manufacturer (src/ShadowBackup.Installer/Package.wxs): Settings > Apps shows it as the publisher.
$script:Publisher = 'Ekin Barış Çakır'
# In the installer manifest's order; the release builds exactly these (Release.psm1).
$script:Architectures = @('x64', 'arm64')
# The Windows Package Manager's own module, which installs winget on a runner that lacks it (Install-WinGetIfMissing):
# exactly this version from the PowerShell Gallery, which installs the winget of the same version.
$script:WinGetClientVersion = '1.29.380'
$script:GuidPattern = '^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$'

function Write-ManifestFile([string] $Path, [string] $Type, [string[]] $Lines) {
    $text = (@("# yaml-language-server: `$schema=https://aka.ms/winget-manifest.$Type.$script:ManifestVersion.schema.json", '') +
        $Lines + @('', "ManifestType: $Type", "ManifestVersion: $script:ManifestVersion") | ForEach-Object { "$_`n" }) -join ''
    [IO.File]::WriteAllText($Path, $text, [Text.UTF8Encoding]::new($false))
}

function New-WingetManifest {
    <#
    .SYNOPSIS
        Writes the release's multi-file winget manifest and returns its folder.
    .DESCRIPTION
        The folder is the one winget-pkgs keeps the version in (manifests/e/EkinBarisC/ShadowBackup/<version>) under
        OutputDirectory, with the version, installer and en-US locale files. The installer file lists the x64 and arm64
        MSIs of the GitHub Release of Tag: machine scope, elevating themselves, an upgrade installs over the old version
        (the MSI's major upgrade), each with its SHA-256 and ProductCode, and the UpgradeCode both share.
    .PARAMETER Installer
        One object per MSI, with Architecture (x64 or arm64), Sha256 (hex), ProductCode and UpgradeCode ("{GUID}").
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Version,
        [Parameter(Mandatory)] [string] $Tag,
        [Parameter(Mandatory)] [object[]] $Installer,
        [Parameter(Mandatory)] [string] $OutputDirectory
    )

    if ($Tag -cne "v$Version") { throw "The version '$Version' is not the one the tag '$Tag' stands for." }

    $given = @($Installer | ForEach-Object { $_.Architecture })
    $expected = ($script:Architectures | Sort-Object) -join ','
    if ((($given | Sort-Object) -join ',') -cne $expected) {
        throw "A release has exactly one x64 and one arm64 MSI; given: $($given -join ', ')."
    }
    foreach ($msi in $Installer) {
        if ("$($msi.Sha256)" -notmatch '^[0-9A-Fa-f]{64}$') { throw "The $($msi.Architecture) MSI's Sha256 is not a SHA-256: '$($msi.Sha256)'." }
        foreach ($field in 'ProductCode', 'UpgradeCode') {
            if ("$($msi.$field)" -notmatch $script:GuidPattern) { throw "The $($msi.Architecture) MSI's $field is not a {GUID}: '$($msi.$field)'." }
        }
    }

    $first = $script:PackageIdentifier.Substring(0, 1).ToLowerInvariant()
    $folder = Join-Path $OutputDirectory "manifests/$first/$($script:PackageIdentifier -replace '\.', '/')/$Version"
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    $package = @("PackageIdentifier: $script:PackageIdentifier", "PackageVersion: $Version")
    $release = "$script:Repository/releases"

    Write-ManifestFile (Join-Path $folder "$script:PackageIdentifier.yaml") 'version' ($package + "DefaultLocale: $script:Locale")

    $installers = foreach ($architecture in $script:Architectures) {
        $msi = $Installer | Where-Object { $_.Architecture -eq $architecture }
        "- Architecture: $architecture"
        "  InstallerUrl: $release/download/$Tag/$(Get-ReleaseAssetName -Version $Version -Kind Msi -Architecture $architecture)"
        "  InstallerSha256: $($msi.Sha256.ToUpperInvariant())"
        "  ProductCode: '$($msi.ProductCode.ToUpperInvariant())'"
        '  AppsAndFeaturesEntries:'
        "  - UpgradeCode: '$($msi.UpgradeCode.ToUpperInvariant())'"
    }
    Write-ManifestFile (Join-Path $folder "$script:PackageIdentifier.installer.yaml") 'installer' ($package + @(
            # The MSI's launch condition: Windows 10 version 2004 or later.
            'MinimumOSVersion: 10.0.19041.0'
            'InstallerType: wix'
            'Scope: machine'
            'UpgradeBehavior: install'
            'ElevationRequirement: elevatesSelf'
            'Installers:'
        ) + $installers)

    Write-ManifestFile (Join-Path $folder "$script:PackageIdentifier.locale.$script:Locale.yaml") 'defaultLocale' ($package + @(
            "PackageLocale: $script:Locale"
            "Publisher: $script:Publisher"
            'PublisherUrl: https://github.com/EkinBarisC'
            "PublisherSupportUrl: $script:Repository/issues"
            "PrivacyUrl: $script:Repository/blob/$Tag/PRIVACY.md"
            'PackageName: Shadow Backup'
            "PackageUrl: $script:Repository"
            'License: MIT'
            "LicenseUrl: $script:Repository/blob/$Tag/LICENSE"
            'ShortDescription: Encrypted, deduplicating, versioned backup for Windows.'
            'Description: Shadow Backup backs up a PC to encrypted, deduplicated, versioned repositories, from consistent VSS snapshots. A Windows service runs the scheduled backups; the tray app and the shadow-backup CLI manage them.'
            'Moniker: shadow-backup'
            'Tags:'
            '- backup'
            '- encryption'
            '- deduplication'
            '- vss'
            '- restore'
            "ReleaseNotesUrl: $release/tag/$Tag"
        ))

    $folder
}

function Invoke-ComMethod($Object, [string] $Name, [object[]] $Arguments) {
    $Object.GetType().InvokeMember($Name, [Reflection.BindingFlags]::InvokeMethod, $null, $Object, $Arguments)
}

function Get-MsiProperty {
    <#
    .SYNOPSIS
        A property of an MSI's Property table (e.g. ProductCode), read with the Windows Installer. Windows only.
    .DESCRIPTION
        Opens the MSI read-only and releases it before returning, so the file can be moved or deleted. Throws when the
        MSI has no such property.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z_][A-Za-z0-9_.]*$')] [string] $Name
    )

    $full = (Resolve-Path -LiteralPath $Path).ProviderPath
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $view = $record = $null
    try {
        $database = Invoke-ComMethod $installer 'OpenDatabase' @($full, 0)
        $view = Invoke-ComMethod $database 'OpenView' @("SELECT ``Value`` FROM ``Property`` WHERE ``Property`` = '$Name'")
        $null = Invoke-ComMethod $view 'Execute' @()
        $record = Invoke-ComMethod $view 'Fetch' @()
        $value = if ($record) { $record.GetType().InvokeMember('StringData', [Reflection.BindingFlags]::GetProperty, $null, $record, @(1)) }
        $null = Invoke-ComMethod $view 'Close' @()
    }
    finally {
        foreach ($object in $record, $view, $database, $installer) {
            if ($null -ne $object) { $null = [Runtime.InteropServices.Marshal]::FinalReleaseComObject($object) }
        }
    }
    if (-not $value) { throw "$Path has no $Name property." }
    $value
}

function Test-WinGet {
    # Whether winget is on this machine's PATH.
    [bool] (Get-Command winget -CommandType Application -ErrorAction SilentlyContinue)
}

function Install-WinGetIfMissing {
    <#
    .SYNOPSIS
        Makes sure winget is on this machine (for winget validate); returns whether it had to install it.
    .DESCRIPTION
        A runner image may come without winget. Then the Windows Package Manager's own module, Microsoft.WinGet.Client,
        is installed at exactly the pinned version from the PowerShell Gallery, and installs the winget of that version
        (Repair-WinGetPackageManager without -Latest). Needs an elevated session.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param()

    if (Test-WinGet) { return $false }
    Install-PSResource -Name Microsoft.WinGet.Client -Version "[$script:WinGetClientVersion]" -Repository PSGallery -TrustRepository -Scope CurrentUser -Quiet
    Import-Module Microsoft.WinGet.Client -RequiredVersion $script:WinGetClientVersion
    Repair-WinGetPackageManager -AllUsers -Force
    $true
}

Export-ModuleMember -Function New-WingetManifest, Get-MsiProperty, Install-WinGetIfMissing
