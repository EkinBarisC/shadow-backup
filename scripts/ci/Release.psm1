<#
.SYNOPSIS
    The rules of the release workflow (.github/workflows/release.yml): which tags release and with what version, what
    the assets are called, the SHA256SUMS file over them, and whether a tag may release at all.
#>

Set-StrictMode -Version Latest

# vMAJOR.MINOR.PATCH with an optional SemVer 2.0 pre-release ("-rc.1"); no build metadata, no leading zeros.
$script:NumericIdentifier = '(0|[1-9][0-9]*)'
$script:PreReleaseIdentifier = '(0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)'
$script:TagPattern = "^v(?<core>$script:NumericIdentifier\.$script:NumericIdentifier\.$script:NumericIdentifier)" +
    "(-(?<pre>$script:PreReleaseIdentifier(\.$script:PreReleaseIdentifier)*))?$"

$script:Architectures = @('x64', 'arm64')

# The MSI's name rule, with {version} and {architecture}: Directory.Build.props' ReleaseMsiName, which the service's
# update check reads too (the MSI it offers is the one the release publishes).
$script:MsiNameRule = ([xml](Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../../Directory.Build.props'))).SelectSingleNode('/Project/PropertyGroup/ReleaseMsiName').InnerText

function Get-ReleaseVersion {
    <#
    .SYNOPSIS
        The version a release tag stands for: "v1.2.3" is 1.2.3, "v1.0.0-rc.1" the pre-release 1.0.0-rc.1.
    .DESCRIPTION
        Returns Version (the tag without its "v": what the binaries and the asset names carry), Core (MAJOR.MINOR.PATCH:
        the MSI's ProductVersion, which cannot carry a pre-release), PreRelease (the suffix, or empty) and IsPreRelease
        (whether the GitHub Release is a pre-release). Throws for a tag that is not vMAJOR.MINOR.PATCH[-pre-release].
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $Tag)

    $name = $Tag -replace '^refs/tags/', ''
    if ($name -cnotmatch $script:TagPattern) {
        throw "'$Tag' is not a release tag: use vMAJOR.MINOR.PATCH, optionally with a SemVer pre-release suffix (v1.0.0-rc.1)."
    }
    $pre = if ($Matches['pre']) { $Matches['pre'] } else { '' }
    [pscustomobject]@{
        Tag          = $name
        Version      = $name.Substring(1)
        Core         = $Matches['core']
        PreRelease   = $pre
        IsPreRelease = [bool] $pre
    }
}

function Get-ReleaseAssetName {
    <#
    .SYNOPSIS
        The file name of a release asset: ShadowBackup-<version>-<arch>.msi, shadow-backup-cli-<version>-win-<arch>.zip.
    .DESCRIPTION
        Without -Kind and -Architecture, every MSI and CLI zip of the release (SHA256SUMS lists exactly these).
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Version,
        [ValidateSet('Msi', 'Cli')] [string] $Kind,
        [ValidateSet('x64', 'arm64')] [string] $Architecture
    )

    $kinds = if ($Kind) { @($Kind) } else { @('Msi', 'Cli') }
    $architectures = if ($Architecture) { @($Architecture) } else { $script:Architectures }
    foreach ($k in $kinds) {
        foreach ($a in $architectures) {
            if ($k -eq 'Msi') { $script:MsiNameRule.Replace('{version}', $Version).Replace('{architecture}', $a) }
            else { "shadow-backup-cli-$Version-win-$a.zip" }
        }
    }
}

function Get-FileSha256 {
    param([string] $Path)
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-Sha256Sums {
    <#
    .SYNOPSIS
        Writes SHA256SUMS in the directory over the named files, in sha256sum's format, and returns its path.
    .DESCRIPTION
        One "<lowercase hex>  <name>" line per file, sorted by name (ordinal), LF line endings, so that
        "sha256sum -c SHA256SUMS" checks it and the service's update check reads it.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Directory,
        [Parameter(Mandatory)] [string[]] $Name
    )

    $sorted = [string[]] $Name.Clone()
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    $text = ($sorted | ForEach-Object { "$(Get-FileSha256 (Join-Path $Directory $_))  $_`n" }) -join ''
    $path = Join-Path $Directory 'SHA256SUMS'
    [IO.File]::WriteAllText($path, $text, [Text.UTF8Encoding]::new($false))
    $path
}

function Test-Sha256Sums {
    <#
    .SYNOPSIS
        Checks a SHA256SUMS file against the files in a directory; returns the problems, nothing when it holds.
    .DESCRIPTION
        Every named file must be listed, present and match its hash; every listed file must be one of the names.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Sums,
        [Parameter(Mandatory)] [string] $Directory,
        [Parameter(Mandatory)] [string[]] $Name
    )

    $listed = @{}
    foreach ($line in ([IO.File]::ReadAllText($Sums) -split "`n")) {
        if (-not $line.Trim()) { continue }
        if ($line -notmatch '^(?<hash>[0-9a-f]{64}) [ *](?<name>.+)$') {
            "SHA256SUMS has a line not in sha256sum's format: '$line'."
            continue
        }
        $listed[$Matches['name']] = $Matches['hash']
    }

    foreach ($file in $Name) {
        $path = Join-Path $Directory $file
        if (-not $listed.ContainsKey($file)) { "$file is not listed in SHA256SUMS." }
        elseif (-not (Test-Path -LiteralPath $path -PathType Leaf)) { "$file is listed in SHA256SUMS but missing." }
        elseif ((Get-FileSha256 $path) -ne $listed[$file]) { "$file does not match its SHA256SUMS hash." }
    }
    foreach ($file in $listed.Keys) {
        if ($Name -cnotcontains $file) { "SHA256SUMS lists $file, which is not a release asset." }
    }
}

function Get-ReleaseRefusal {
    <#
    .SYNOPSIS
        Why a tag may not release, or nothing when it may: it must be a release tag, on a commit main contains.
    .PARAMETER MainRef
        The ref of main in the repository, e.g. "origin/main" after fetching it.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)] [string] $Tag,
        [Parameter(Mandatory)] [string] $Commit,
        [Parameter(Mandatory)] [string] $MainRef,
        [string] $Repository = '.'
    )

    try { $null = Get-ReleaseVersion -Tag $Tag }
    catch { return $_.Exception.Message }

    & git -C $Repository merge-base --is-ancestor $Commit $MainRef 2>$null
    $reachable = $LASTEXITCODE -eq 0
    # The answer is the return value: git's exit code must not fail the caller's step (Actions exits with it).
    $global:LASTEXITCODE = 0
    if (-not $reachable) {
        return "$Tag points at $Commit, which is not on ${MainRef}: only commits reachable from main are released."
    }
}

function Get-UpgradeBaseline {
    <#
    .SYNOPSIS
        The published release whose MSI the upgrade tests install as the "previous" version, or nothing: then CI builds
        an MSI of version 0.0.1 from the same source instead.
    .DESCRIPTION
        The latest published release (its tag, as "gh release view" names it; empty when the repository has none), when
        it is a stable release older than the version being built: an upgrade goes from a lower version to a higher one.
        Returns it as Get-ReleaseVersion does.
    .PARAMETER Building
        The version core being built (MAJOR.MINOR.PATCH).
    #>
    [CmdletBinding()]
    param(
        [AllowEmptyString()] [string] $LatestTag,
        [Parameter(Mandatory)] [string] $Building
    )

    if (-not $LatestTag) { return }
    try { $latest = Get-ReleaseVersion -Tag $LatestTag }
    catch { return }
    if (-not $latest.IsPreRelease -and [version] $latest.Core -lt [version] $Building) { $latest }
}

Export-ModuleMember -Function Get-ReleaseVersion, Get-ReleaseAssetName, New-Sha256Sums, Test-Sha256Sums, Get-ReleaseRefusal, Get-UpgradeBaseline
