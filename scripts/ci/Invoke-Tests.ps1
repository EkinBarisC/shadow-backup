<#
.SYNOPSIS
    Runs every test project of the solution (already built in Release) for one CI leg, with code coverage.

.DESCRIPTION
    First proves the process has the leg's role: the elevated leg must have Administrators enabled in its token, the
    non-elevated leg must not have Administrators in its token at all (not even as a deny-only group, as a filtered
    administrator token would). Then runs the tests one project at a time, writing TRX and xUnit XML reports, a
    Cobertura coverage report per project and the service test hosts' logs (service-logs) into the results folder.

    The non-elevated leg runs this script as a freshly created standard user (Invoke-AsStandardUser.ps1).

.EXAMPLE
    ./Invoke-Tests.ps1 -ResultsDirectory TestResults -Leg elevated
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ResultsDirectory,
    [Parameter(Mandatory)] [ValidateSet('elevated', 'non-elevated')] [string] $Leg
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$administrators = 'S-1-5-32-544'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdministrator = [Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
# Every group in the token, deny-only ones included (WindowsIdentity.Groups leaves those out).
$groups = @(whoami.exe /groups /fo csv)
if ($LASTEXITCODE) { throw 'whoami /groups failed.' }
$inToken = [bool] ($groups -match "`"$administrators`"")
Write-Host "Test host account: $($identity.Name) ($($identity.User)); Administrators in token: $inToken; elevated: $isAdministrator"
if ($Leg -eq 'elevated' -and -not $isAdministrator) {
    throw "The elevated leg runs as $($identity.Name), which is not an elevated administrator."
}
if ($Leg -eq 'non-elevated' -and ($isAdministrator -or $inToken)) {
    throw "The non-elevated leg runs as $($identity.Name), whose token has Administrators ($administrators)."
}

# TEMPORARY diagnostics (M4-02): what MSBuild sees for this account.
dotnet msbuild tests/ShadowBackup.Core.Tests/ShadowBackup.Core.Tests.csproj -p:Configuration=Release `
    -getProperty:NuGetPackageRoot -getProperty:IsTestingPlatformApplication -getProperty:UseMicrosoftTestingPlatformRunner
Write-Host "NUGET_PACKAGES=$env:NUGET_PACKAGES exists: $(if ($env:NUGET_PACKAGES) { Test-Path $env:NUGET_PACKAGES })"

# ServiceTestHost keeps each in-process service's logs here (its data folder is deleted with the test).
$env:SHADOWBACKUP_TEST_SERVICE_LOGS = Join-Path $ResultsDirectory 'service-logs'

# One test project at a time: each already runs its classes in parallel, and the hosted runners have 4 cores, so
# several at once starve the timing-sensitive service tests (scheduler patience, host shutdown).
dotnet test --solution ShadowBackup.slnx --configuration Release --no-build --max-parallel-test-modules 1 `
    --results-directory $ResultsDirectory --report-xunit-trx --report-xunit-xml `
    --coverage --coverage-output-format cobertura
exit $LASTEXITCODE
