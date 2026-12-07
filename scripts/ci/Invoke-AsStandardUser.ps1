<#
.SYNOPSIS
    Runs a PowerShell script as a freshly created local standard user, then deletes the account.

.DESCRIPTION
    For the non-elevated CI leg, on an ephemeral CI runner only: it creates a local account, which is never to be done on
    a developer's own PC. The account is a member of Users only, with a random password kept in this process. The script
    runs in pwsh started as that account (CreateProcessWithLogonW, with its own profile), its output streamed to this
    console; the listed environment variables are passed on. The account gets modify access to -ModifyAccess folders and
    read access to -ReadAccess folders first. Exits with the script's exit code.

.EXAMPLE
    ./Invoke-AsStandardUser.ps1 -FilePath ./Invoke-Tests.ps1 -ArgumentList '-Leg', 'non-elevated' `
        -ModifyAccess $env:GITHUB_WORKSPACE -ReadAccess $nugetPackages -Variable PATH, DOTNET_ROOT
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $FilePath,
    [string[]] $ArgumentList = @(),
    [string] $WorkingDirectory = (Get-Location).Path,
    [string[]] $ModifyAccess = @(),
    [string[]] $ReadAccess = @(),
    [string[]] $Variable = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (-not $env:GITHUB_ACTIONS) {
    throw 'Invoke-AsStandardUser.ps1 creates a local account: it runs on CI runners only.'
}

function Invoke-Net([string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new('net.exe')
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    # Never the console's input: a question from net would wait on it for good; with no input it fails instead.
    $process.StandardInput.Close()
    $errors = $process.StandardError.ReadToEndAsync()
    [void] $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode) { throw "net $($Arguments[0]) $($Arguments[1]) failed ($($process.ExitCode)): $($errors.Result)" }
}

function ConvertTo-Literal([string] $Value) { "'" + $Value.Replace("'", "''") + "'" }

$name = 'sbci' + [Security.Cryptography.RandomNumberGenerator]::GetHexString(8, $true)
# 14 characters at most: for a longer password "net user" asks a yes/no question, in the language of Windows.
$plain = 'Aa1!' + [Security.Cryptography.RandomNumberGenerator]::GetHexString(10)
Invoke-Net 'user', $name, $plain, '/add', '/comment:Shadow Backup CI standard-user leg (safe to delete)'
try {
    $account = "$env:COMPUTERNAME\$name"
    foreach ($folder in $ModifyAccess) {
        icacls.exe $folder /grant "${account}:(OI)(CI)M" /Q | Out-Null
        if ($LASTEXITCODE) { throw "Could not give $account modify access to $folder." }
    }
    foreach ($folder in $ReadAccess) {
        icacls.exe $folder /grant "${account}:(OI)(CI)RX" /Q | Out-Null
        if ($LASTEXITCODE) { throw "Could not give $account read access to $folder." }
    }

    # The account's own environment (profile, TEMP), plus the variables passed on; errors go to the same output.
    $command = [Text.StringBuilder]::new()
    [void] $command.AppendLine('$ErrorActionPreference = ''Stop''')
    [void] $command.AppendLine('[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)')
    foreach ($item in $Variable) {
        $value = [Environment]::GetEnvironmentVariable($item)
        if ($null -ne $value) { [void] $command.AppendLine("`${env:$item} = $(ConvertTo-Literal $value)") }
    }
    $arguments = ($ArgumentList | ForEach-Object { if ($_ -match '^-\w+$') { $_ } else { ConvertTo-Literal $_ } }) -join ' '
    [void] $command.AppendLine("& $(ConvertTo-Literal $FilePath) $arguments 2>&1 | ForEach-Object { `"`$_`" }")
    [void] $command.AppendLine('exit $LASTEXITCODE')
    # In a script file: CreateProcessWithLogonW takes a command line of 1024 characters at most.
    $wrapper = Join-Path ($env:RUNNER_TEMP ?? [IO.Path]::GetTempPath()) "$name.ps1"
    Set-Content -LiteralPath $wrapper -Value $command.ToString() -Encoding utf8
    icacls.exe $wrapper /grant "${account}:RX" /Q | Out-Null
    if ($LASTEXITCODE) { throw "Could not give $account read access to $wrapper." }

    $start = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    foreach ($argument in '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', $wrapper) {
        $start.ArgumentList.Add($argument)
    }
    $start.UserName = $name
    $start.Domain = '.'
    $start.Password = ConvertTo-SecureString $plain -AsPlainText -Force
    $start.LoadUserProfile = $true
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $WorkingDirectory
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $start.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)

    Write-Host "Running $FilePath as the standard user $account."
    $process = [Diagnostics.Process]::Start($start)
    $errors = $process.StandardError.ReadToEndAsync()
    while ($null -ne ($line = $process.StandardOutput.ReadLine())) { Write-Host $line }
    $process.WaitForExit()
    if ($errors.Result) { Write-Host $errors.Result }
    $exitCode = $process.ExitCode
}
finally {
    Invoke-Net 'user', $name, '/delete'
}
exit $exitCode
