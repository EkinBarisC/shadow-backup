<#
.SYNOPSIS
    Installs the Shadow Backup service from this checkout for development (until the M4 installer exists).

.DESCRIPTION
    Run from an elevated PowerShell. The script:
      - publishes ShadowBackup.Service to artifacts\service;
      - creates the local "Shadow Backup Users" group and adds the current user (sign out and in for it to apply);
      - registers the "Shadow Backup" Windows Event Log source;
      - registers the ShadowBackup service as LocalSystem, starting at boot and restarting after a crash;
      - starts it;
      - publishes the app (ShadowBackup.App) to artifacts\app and registers its sign-in entry for the current user (the
        per-user Run value that starts it in the tray, as the app's first run and Settings do; the MSI takes this over in M4).

    With -Uninstall it stops and removes the service and the event source, and removes the app's sign-in entry. The
    group is kept, since other accounts may be members; remove it with Remove-LocalGroup if wanted.

    The service can also run without being installed, as a console app:
        dotnet run --project src\ShadowBackup.Service
    It then listens on the same pipe under your own account (use --ShadowBackup:PipeName=<name> for another pipe,
    and --ShadowBackup:DataDirectory=<folder> to keep its logs elsewhere).

.EXAMPLE
    .\scripts\dev-setup.ps1
    shadow-backup service status
#>
[CmdletBinding()]
param(
    [switch] $Uninstall,
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$serviceName = 'ShadowBackup'
$displayName = 'Shadow Backup'
$groupName = 'Shadow Backup Users'
$eventSource = 'Shadow Backup'
$repoRoot = Split-Path -Parent $PSScriptRoot
$installDir = Join-Path $repoRoot 'artifacts\service'
$appDir = Join-Path $repoRoot 'artifacts\app'
# The app's sign-in entry: the same per-user Run value the app writes (StartAtSignIn.cs).
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runValue = 'ShadowBackup'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell.'
}

function Remove-ShadowBackupService {
    $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($existing) {
        if ($existing.Status -ne 'Stopped') {
            Stop-Service -Name $serviceName -Force
            $existing.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
        & sc.exe delete $serviceName | Out-Null
        Write-Host "Removed the $serviceName service."
    }
}

if ($Uninstall) {
    Remove-ShadowBackupService
    if (Get-ItemProperty -Path $runKey -Name $runValue -ErrorAction SilentlyContinue) {
        Remove-ItemProperty -Path $runKey -Name $runValue
        Write-Host "Removed the app's sign-in entry."
    }
    if ([Diagnostics.EventLog]::SourceExists($eventSource)) {
        [Diagnostics.EventLog]::DeleteEventSource($eventSource)
        Write-Host "Removed the '$eventSource' event source."
    }
    return
}

# Stop any previous install first: its files are about to be replaced.
Remove-ShadowBackupService

Write-Host "Publishing ShadowBackup.Service to $installDir ..."
& dotnet publish (Join-Path $repoRoot 'src\ShadowBackup.Service\ShadowBackup.Service.csproj') -c $Configuration -o $installDir --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

if (-not (Get-LocalGroup -Name $groupName -ErrorAction SilentlyContinue)) {
    New-LocalGroup -Name $groupName -Description 'Accounts that may use the Shadow Backup service.' | Out-Null
    Write-Host "Created the local group '$groupName'."
}

$currentUser = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$isMember = Get-LocalGroupMember -Group $groupName -ErrorAction SilentlyContinue | Where-Object { $_.Name -eq $currentUser }
if (-not $isMember) {
    Add-LocalGroupMember -Group $groupName -Member $currentUser
    Write-Host "Added $currentUser to '$groupName'. Sign out and back in for the membership to apply."
}

if (-not [Diagnostics.EventLog]::SourceExists($eventSource)) {
    [Diagnostics.EventLog]::CreateEventSource($eventSource, 'Application')
    Write-Host "Registered the '$eventSource' event source."
}

$binary = Join-Path $installDir 'ShadowBackup.Service.exe'
New-Service -Name $serviceName -DisplayName $displayName -BinaryPathName "`"$binary`"" -StartupType Automatic `
    -Description 'Runs Shadow Backup plans, owns the repositories and serves the Shadow Backup clients.' | Out-Null

# Restart after a crash: after 1 minute, twice, then after 5 minutes; the failure count resets after a day.
& sc.exe failure $serviceName reset= 86400 actions= restart/60000/restart/60000/restart/300000 | Out-Null

Start-Service -Name $serviceName
Write-Host "The $serviceName service is running as LocalSystem. Check it with: shadow-backup service status"

# A running copy of the app (in the tray since sign-in) holds its files: close it, or the publish cannot replace them.
$appExe = Join-Path $appDir 'ShadowBackup.exe'
$running = Get-Process -Name 'ShadowBackup' -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $appExe }
if ($running) {
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    Write-Host 'Closed the running app so its files can be replaced; start it again when the script is done.'
}

Write-Host "Publishing ShadowBackup.App to $appDir ..."
& dotnet publish (Join-Path $repoRoot 'src\ShadowBackup.App\ShadowBackup.App.csproj') -c $Configuration -o $appDir --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish of the app failed.' }

$app = $appExe
New-Item -Path $runKey -Force | Out-Null
Set-ItemProperty -Path $runKey -Name $runValue -Value "`"$app`" --tray"
Write-Host "Registered the app's sign-in entry: it starts in the tray when you sign in ($app)."
