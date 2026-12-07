<#
.SYNOPSIS
    Checks the portable CLI zip the way disaster recovery uses it: on a PC without Shadow Backup installed, extracted
    anywhere, it reports the release's version and backs up and restores a repository folder with --offline.
.DESCRIPTION
    Refuses to run where a ShadowBackup service exists, since the point is that the zip needs nothing installed. Run by
    the ci workflow for a release build, before the installer tests install the MSI.
.PARAMETER Version
    The version the CLI must report (--version, without the "+commit" build metadata).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Zip,
    [Parameter(Mandatory)] [string] $Version
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (Get-Service -Name ShadowBackup -ErrorAction SilentlyContinue) {
    throw 'A ShadowBackup service exists on this machine: the portable CLI must be checked where Shadow Backup is not installed.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) "portable-cli-$([guid]::NewGuid().ToString('N'))"
$cli = Join-Path $work 'cli'
Expand-Archive -LiteralPath $Zip -DestinationPath $cli
$exe = Join-Path $cli 'shadow-backup.exe'

function Invoke-Cli {
    $output = & $exe @args 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0) { throw "shadow-backup $args failed with exit code ${LASTEXITCODE}:`n$($output -join "`n")" }
    $output
}

try {
    $reported = ((Invoke-Cli --version) -join '').Trim() -replace '\+.*$', ''
    if ($reported -cne $Version) { throw "The CLI reports version '$reported', not '$Version'." }
    "The portable CLI reports version $reported."

    $source = Join-Path $work 'Documents'
    New-Item -ItemType Directory -Force -Path (Join-Path $source 'sub') | Out-Null
    [IO.File]::WriteAllText((Join-Path $source 'a.txt'), 'alpha')
    [IO.File]::WriteAllBytes((Join-Path $source 'sub\b.bin'), [byte[]] (0..255))
    $repository = Join-Path $work 'repository'
    $restored = Join-Path $work 'restored'

    # The CLI reads the repository password from the environment rather than prompting.
    $env:SHADOW_BACKUP_PASSWORD = "portable-$([guid]::NewGuid().ToString('N'))"
    Invoke-Cli init --offline --repo $repository | Out-Null
    $backup = Invoke-Cli backup --offline --repo $repository $source
    $snapshot = @($backup | Select-String -Pattern '^Snapshot (\S+) saved$')
    if ($snapshot.Count -ne 1) { throw "The backup named no snapshot:`n$($backup -join "`n")" }
    Invoke-Cli restore --offline --repo $repository $snapshot[0].Matches[0].Groups[1].Value --target $restored | Out-Null

    foreach ($file in 'a.txt', 'sub\b.bin') {
        $original = (Get-FileHash -LiteralPath (Join-Path $source $file) -Algorithm SHA256).Hash
        $copy = Join-Path $restored "Documents\$file"
        if (-not (Test-Path -LiteralPath $copy) -or (Get-FileHash -LiteralPath $copy -Algorithm SHA256).Hash -ne $original) {
            throw "The offline restore did not bring back $file."
        }
    }
    'The portable CLI backed up and restored a repository folder offline.'
}
finally {
    Remove-Item Env:SHADOW_BACKUP_PASSWORD -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
