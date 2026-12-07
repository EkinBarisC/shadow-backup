<#
.SYNOPSIS
    Writes THIRD-PARTY-NOTICES.txt for the MSI: the license of every package the service, the app and the CLI ship.

.DESCRIPTION
    Called by ShadowBackup.Installer.wixproj after it publishes the payload and before Harvest.ps1, so the file installs
    beside the app (Settings > About opens it). What ships is what the self-contained publishes' .deps.json files list:
    every NuGet package and runtime pack (the .NET, ASP.NET Core and Windows App SDK runtimes), not build-only packages.

    For each, from the restored package in the NuGet packages folder: its license file (the nuspec's, or a LICENSE file
    in the package) and its own third-party notices, or, for a package that only names an SPDX license, that license's
    standard text (Licenses\*.txt) with the package's copyright. A package whose license cannot be found fails the build,
    so a new dependency is never shipped without its notice. Texts already written are referred to, not repeated.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PayloadRoot,
    [Parameter(Mandatory)] [string] $PackagesFolder,
    [Parameter(Mandatory)] [string] $LicensesFolder,
    [Parameter(Mandatory)] [string] $Output
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# The packages the publishes ship: id and version, from each top-level .deps.json of the payload's folders.
$packages = @{}
foreach ($deps in Get-ChildItem -LiteralPath $PayloadRoot -Directory | ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Filter '*.deps.json' -File }) {
    $json = Get-Content -LiteralPath $deps.FullName -Raw | ConvertFrom-Json
    foreach ($library in $json.libraries.PSObject.Properties) {
        if ($library.Value.type -notin 'package', 'runtimepack') { continue }
        $id, $version = $library.Name.Split('/', 2)
        if ($library.Value.type -eq 'runtimepack') { $id = $id -replace '^runtimepack\.', '' }
        $packages["$($id.ToLowerInvariant())/$($version.ToLowerInvariant())"] = [pscustomobject] @{ Id = $id; Version = $version }
    }
}
if ($packages.Count -eq 0) { throw "No packages in the .deps.json files under '$PayloadRoot'." }

function Read-Text([string] $path) {
    return ([IO.File]::ReadAllText($path, [Text.Encoding]::UTF8).Replace("`r`n", "`n").Trim())
}

function Get-RootFile([string] $folder, [string] $pattern) {
    return @(Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.Name -match $pattern } | Sort-Object Name)
}

$texts = @{}      # SHA-256 of a text -> the package that first wrote it
$sections = [Collections.Generic.List[string]]::new()
foreach ($package in $packages.Values | Sort-Object { $_.Id.ToLowerInvariant() }, Version) {
    $folder = Join-Path $PackagesFolder "$($package.Id.ToLowerInvariant())\$($package.Version.ToLowerInvariant())"
    $nuspecFile = Get-RootFile $folder '\.nuspec$' | Select-Object -First 1
    if (-not $nuspecFile) { throw "Package $($package.Id) $($package.Version) is not in '$PackagesFolder' (restore first)." }

    [xml] $nuspec = Get-Content -LiteralPath $nuspecFile.FullName -Raw
    $metadata = $nuspec.package.metadata
    $field = { param($name) $node = $metadata.SelectSingleNode("*[local-name()='$name']"); if ($node) { $node.InnerText.Trim() } else { '' } }
    $licenseNode = $metadata.SelectSingleNode("*[local-name()='license']")
    $copyright = & $field 'copyright'
    if (-not $copyright) { $copyright = "Copyright (c) $(& $field 'authors')" }

    $licenseFiles = @()
    $licenseName = ''
    if ($licenseNode -and $licenseNode.GetAttribute('type') -eq 'file') {
        $licenseFiles = @(Join-Path $folder $licenseNode.InnerText.Trim())
        $licenseName = 'see the license text'
    }
    else {
        if ($licenseNode) { $licenseName = $licenseNode.InnerText.Trim() }
        $licenseFiles = @(Get-RootFile $folder '^(license|licence|copying)(\.(txt|md))?$' | ForEach-Object FullName)
    }
    $noticeFiles = @(Get-RootFile $folder '^(third-?party-?notices?|notice)(\.(txt|md))?$' | ForEach-Object FullName)

    $bodies = [Collections.Generic.List[string]]::new()
    if ($licenseFiles.Count -gt 0) {
        foreach ($file in $licenseFiles) {
            if (-not (Test-Path -LiteralPath $file)) { throw "Package $($package.Id) $($package.Version): its license file '$file' is missing." }
            $bodies.Add((Read-Text $file))
        }
    }
    elseif ($licenseName -and (Test-Path -LiteralPath (Join-Path $LicensesFolder "$licenseName.txt"))) {
        $bodies.Add((Read-Text (Join-Path $LicensesFolder "$licenseName.txt")).Replace('{copyright}', $copyright))
    }
    elseif (-not $licenseName -and ($licenseUrl = & $field 'licenseUrl') -and $licenseUrl -notmatch 'deprecateLicenseUrl') {
        # An old-style package that only links its license (the Windows SDK's projection).
        $licenseName = $licenseUrl
        $bodies.Add("Its license terms are at $licenseUrl.")
    }
    else {
        throw "Package $($package.Id) $($package.Version): no license file, and no standard text for its license '$licenseName' in '$LicensesFolder'."
    }
    foreach ($file in $noticeFiles) { $bodies.Add((Read-Text $file)) }

    $section = [Text.StringBuilder]::new()
    [void] $section.AppendLine("$($package.Id) $($package.Version)")
    [void] $section.AppendLine('-' * 79)
    if ($licenseName) { [void] $section.AppendLine("License: $licenseName") }
    $project = & $field 'projectUrl'
    if ($project) { [void] $section.AppendLine("Project: $project") }
    [void] $section.AppendLine($copyright).AppendLine()
    foreach ($body in $bodies) {
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $hash = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($body))) } finally { $sha.Dispose() }
        if ($texts.ContainsKey($hash)) {
            [void] $section.AppendLine("(The same text as for $($texts[$hash]) above.)").AppendLine()
        }
        else {
            $texts[$hash] = "$($package.Id) $($package.Version)"
            [void] $section.AppendLine($body).AppendLine()
        }
    }
    $sections.Add($section.ToString())
}

$header = @"
Shadow Backup: third-party notices

Shadow Backup is licensed under the MIT License (LICENSE.txt). It includes the following third-party components,
each under its own license. This file lists every package that the installed service, app and command line include.
"@
$content = ($header.Replace("`r`n", "`n") + "`n`n" + ('=' * 79) + "`n`n" + ($sections -join "`n")).Replace("`r`n", "`n").Replace("`n", "`r`n")
[IO.File]::WriteAllText($Output, $content, (New-Object Text.UTF8Encoding $false))
Write-Host "Notices.ps1: $($packages.Count) packages, $($texts.Count) distinct texts, $([math]::Round((Get-Item -LiteralPath $Output).Length / 1KB)) KB."
