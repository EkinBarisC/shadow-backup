<#
.SYNOPSIS
    Fails a CI test leg whose role-dependent tests skipped instead of running.

.DESCRIPTION
    Reads the xUnit XML reports (--report-xunit-xml) in a results folder and checks that:
      - no test skipped saying it "runs in the <leg> CI leg" (Elevation.Required in the elevated leg,
        Elevation.MustNotBe in the non-elevated leg): in its own leg such a test must run;
      - every required test class ran at least one test and skipped none for this leg's reason.
    Writes a per-assembly table and the list of skipped tests to the GitHub job summary when there is one.

.EXAMPLE
    ./Assert-TestLeg.ps1 -ResultsDirectory TestResults -Leg elevated `
        -RequiredClass ShadowBackup.Tests.CrashConsistencyTests, Vss.Net.Tests.SnapshotSetTests
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ResultsDirectory,
    [Parameter(Mandatory)] [ValidateSet('elevated', 'non-elevated')] [string] $Leg,
    [string[]] $RequiredClass = @()
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$reports = @(Get-ChildItem -Path $ResultsDirectory -Filter '*.xml' -Recurse -File)
if ($reports.Count -eq 0) {
    throw "No xUnit XML reports in '$ResultsDirectory'. Run the tests with --report-xunit-xml."
}

$tests = foreach ($report in $reports) {
    [xml] $xml = Get-Content -LiteralPath $report.FullName -Raw
    foreach ($assembly in $xml.SelectNodes('/assemblies/assembly')) {
        foreach ($test in $assembly.SelectNodes('.//test')) {
            $reason = $test.SelectSingleNode('reason')
            [pscustomobject] @{
                Assembly = [IO.Path]::GetFileNameWithoutExtension($assembly.GetAttribute('name'))
                Class    = $test.GetAttribute('type')
                Name     = $test.GetAttribute('name')
                Result   = $test.GetAttribute('result')
                Reason   = if ($reason) { $reason.InnerText.Trim() } else { '' }
            }
        }
    }
}
$tests = @($tests)

# "runs in the elevated CI leg" must not match "runs in the non-elevated CI leg".
$ownLeg = "runs in the $Leg CI leg"
$skippedForThisLeg = @($tests | Where-Object { $_.Result -eq 'Skip' -and $_.Reason -clike "*$ownLeg*" })

$problems = [Collections.Generic.List[string]]::new()
foreach ($test in $skippedForThisLeg) {
    $problems.Add("Skipped in its own ($Leg) leg: $($test.Name) - $($test.Reason)")
}
foreach ($class in $RequiredClass) {
    $ran = @($tests | Where-Object { $_.Class -eq $class -and $_.Result -in 'Pass', 'Fail' })
    if ($ran.Count -eq 0) {
        $problems.Add("Required test class $class ran no tests.")
    }
}

$summary = [Text.StringBuilder]::new()
[void] $summary.AppendLine("### Tests ($Leg leg)").AppendLine()
[void] $summary.AppendLine('| Assembly | Passed | Failed | Skipped |').AppendLine('|---|---:|---:|---:|')
foreach ($group in $tests | Group-Object Assembly | Sort-Object Name) {
    $count = { param($result) @($group.Group | Where-Object Result -eq $result).Count }
    [void] $summary.AppendLine("| $($group.Name) | $(& $count 'Pass') | $(& $count 'Fail') | $(& $count 'Skip') |")
}
foreach ($class in $RequiredClass) {
    $ran = @($tests | Where-Object { $_.Class -eq $class -and $_.Result -in 'Pass', 'Fail' }).Count
    [void] $summary.AppendLine().Append("Required: ``$class`` ran $ran tests.")
}
$skipped = @($tests | Where-Object Result -eq 'Skip')
if ($skipped.Count -gt 0) {
    [void] $summary.AppendLine().AppendLine().AppendLine('<details><summary>Skipped tests</summary>').AppendLine()
    foreach ($test in $skipped | Sort-Object Name) {
        [void] $summary.AppendLine("- ``$($test.Name)``: $($test.Reason)")
    }
    [void] $summary.AppendLine().AppendLine('</details>')
}
if ($problems.Count -gt 0) {
    [void] $summary.AppendLine().AppendLine('**Failed:**').AppendLine()
    foreach ($problem in $problems) { [void] $summary.AppendLine("- $problem") }
}

$text = $summary.ToString()
Write-Host $text
if ($env:GITHUB_STEP_SUMMARY) {
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $text -Encoding utf8
}

if ($problems.Count -gt 0) {
    foreach ($problem in $problems) { Write-Host "::error title=Test leg ($Leg)::$problem" }
    exit 1
}
