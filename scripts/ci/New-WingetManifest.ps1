<#
.SYNOPSIS
    Writes the release's winget manifest from its two MSIs and returns the manifest's folder. Windows only.
.DESCRIPTION
    Hashes ShadowBackup-<version>-x64.msi and ShadowBackup-<version>-arm64.msi in AssetsDirectory and reads each one's
    ProductCode and UpgradeCode (each build of the MSI has its own ProductCode), then writes the manifest
    (Winget.psm1) under OutputDirectory. Run by the release workflow's winget job.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Tag,
    [Parameter(Mandatory)] [string] $AssetsDirectory,
    [Parameter(Mandatory)] [string] $OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Release.psm1') -Force
Import-Module (Join-Path $PSScriptRoot 'Winget.psm1') -Force

$installers = foreach ($architecture in 'x64', 'arm64') {
    $msi = Join-Path $AssetsDirectory (Get-ReleaseAssetName -Version $Version -Kind Msi -Architecture $architecture)
    if (-not (Test-Path -LiteralPath $msi -PathType Leaf)) { throw "The release's $architecture MSI is missing: $msi." }
    [pscustomobject]@{
        Architecture = $architecture
        Sha256       = (Get-FileHash -LiteralPath $msi -Algorithm SHA256).Hash
        ProductCode  = Get-MsiProperty -Path $msi -Name ProductCode
        UpgradeCode  = Get-MsiProperty -Path $msi -Name UpgradeCode
    }
}

New-WingetManifest -Version $Version -Tag $Tag -Installer $installers -OutputDirectory $OutputDirectory
