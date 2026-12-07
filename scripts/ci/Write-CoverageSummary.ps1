<#
.SYNOPSIS
    Summarizes the Cobertura coverage reports of a CI test leg into the job summary.

.DESCRIPTION
    Reads every *.cobertura.xml in a results folder (one per test project, from Microsoft.Testing.Platform's code
    coverage extension: --coverage --coverage-output-format cobertura) and merges them: a line counts as covered when
    any test project covered it, and a branching line counts its best-covered report. Writes a per-assembly table of
    line and branch coverage to the console and, when there is one, the GitHub job summary. There is no threshold
    (ADR 0018): it only makes coverage visible.

.EXAMPLE
    ./Write-CoverageSummary.ps1 -ResultsDirectory TestResults -Title 'Coverage (elevated leg, x64)'
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $ResultsDirectory,
    [string] $Title = 'Coverage'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$reports = @(Get-ChildItem -Path $ResultsDirectory -Filter '*.cobertura.xml' -Recurse -File)

# Assembly -> "file:line" -> covered branches, branches (0/0 for a line without branches), hit.
$assemblies = @{}
foreach ($report in $reports) {
    [xml] $xml = Get-Content -LiteralPath $report.FullName -Raw
    foreach ($package in $xml.SelectNodes('/coverage/packages/package')) {
        $name = $package.GetAttribute('name')
        if (-not $assemblies.ContainsKey($name)) { $assemblies[$name] = @{} }
        $lines = $assemblies[$name]
        foreach ($class in $package.SelectNodes('classes/class')) {
            $file = $class.GetAttribute('filename')
            foreach ($line in $class.SelectNodes('lines/line')) {
                $key = "${file}:$($line.GetAttribute('number'))"
                $hit = [long] $line.GetAttribute('hits') -gt 0
                $covered = 0
                $total = 0
                if ($line.GetAttribute('condition-coverage') -match '\((\d+)/(\d+)\)') {
                    $covered = [int] $Matches[1]
                    $total = [int] $Matches[2]
                }
                $seen = $lines[$key]
                if ($null -eq $seen) {
                    $lines[$key] = [pscustomobject] @{ Hit = $hit; Covered = $covered; Total = $total }
                }
                else {
                    $seen.Hit = $seen.Hit -or $hit
                    $seen.Covered = [Math]::Max($seen.Covered, $covered)
                    $seen.Total = [Math]::Max($seen.Total, $total)
                }
            }
        }
    }
}

function Format-Rate([long] $covered, [long] $valid) {
    if ($valid -eq 0) { return 'n/a' }
    '{0:0.0}% ({1}/{2})' -f (100.0 * $covered / $valid), $covered, $valid
}

$summary = [Text.StringBuilder]::new()
[void] $summary.AppendLine("### $Title").AppendLine()
if ($reports.Count -eq 0) {
    [void] $summary.AppendLine("No coverage reports in ``$ResultsDirectory``.")
}
else {
    [void] $summary.AppendLine('| Assembly | Lines | Branches |').AppendLine('|---|---:|---:|')
    $all = [pscustomobject] @{ Lines = 0L; Hit = 0L; Branches = 0L; Covered = 0L }
    foreach ($name in $assemblies.Keys | Sort-Object) {
        $values = @($assemblies[$name].Values)
        $lines = $values.Count
        $hit = @($values | Where-Object Hit).Count
        $branches = ($values | Measure-Object -Property Total -Sum).Sum
        $covered = ($values | Measure-Object -Property Covered -Sum).Sum
        [void] $summary.AppendLine("| $name | $(Format-Rate $hit $lines) | $(Format-Rate $covered $branches) |")
        $all.Lines += $lines; $all.Hit += $hit; $all.Branches += $branches; $all.Covered += $covered
    }
    [void] $summary.AppendLine("| **Total** | **$(Format-Rate $all.Hit $all.Lines)** | **$(Format-Rate $all.Covered $all.Branches)** |")
    [void] $summary.AppendLine().AppendLine("Merged from $($reports.Count) reports, one per test project. No threshold (ADR 0018).")
}

$text = $summary.ToString()
Write-Host $text
if ($env:GITHUB_STEP_SUMMARY) {
    Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $text -Encoding utf8
}
