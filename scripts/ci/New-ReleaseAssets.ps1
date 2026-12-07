<#
.SYNOPSIS
    Puts one architecture's release assets into a folder under their release names: the MSI, and the portable CLI zip.
.DESCRIPTION
    The CLI zip holds the self-contained CLI publish the MSI was built from (ShadowBackup.Installer's payload), so the
    portable CLI is byte for byte the one the MSI installs. Run by the ci workflow when the release workflow calls it.
.PARAMETER CliPayload
    The CLI's publish folder in the MSI's payload (ShadowBackup.Installer.wixproj, PayloadDirectory\cli).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateSet('x64', 'arm64')] [string] $Platform,
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Msi,
    [Parameter(Mandatory)] [string] $CliPayload,
    [Parameter(Mandatory)] [string] $OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Release.psm1') -Force

if (-not (Test-Path -LiteralPath (Join-Path $CliPayload 'shadow-backup.exe') -PathType Leaf)) {
    throw "No CLI publish in '$CliPayload' (shadow-backup.exe is missing)."
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$msiAsset = Join-Path $OutputDirectory (Get-ReleaseAssetName -Version $Version -Kind Msi -Architecture $Platform)
$cliAsset = Join-Path $OutputDirectory (Get-ReleaseAssetName -Version $Version -Kind Cli -Architecture $Platform)

Copy-Item -LiteralPath $Msi -Destination $msiAsset -Force
if (Test-Path -LiteralPath $cliAsset) { Remove-Item -LiteralPath $cliAsset -Force }
# The files at the zip's root: extract it anywhere and run shadow-backup.exe.
Compress-Archive -Path (Join-Path $CliPayload '*') -DestinationPath $cliAsset -CompressionLevel Optimal

foreach ($asset in $msiAsset, $cliAsset) {
    $item = Get-Item -LiteralPath $asset
    "Release asset: ``$($item.Name)``, $([math]::Round($item.Length / 1MB, 1)) MB"
}
