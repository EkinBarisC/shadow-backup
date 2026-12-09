<#
.SYNOPSIS
    Fails when a GitHub workflow or composite action breaks the repository's hardening rules.

.DESCRIPTION
    Runs Get-WorkflowProblem (CiLint.psm1) on every YAML file under .github/workflows and .github/actions: remote
    actions pinned by full commit SHA, every job declaring its permissions, no pull_request_target and no secrets
    in workflows that pull requests trigger.

.EXAMPLE
    ./Assert-WorkflowHardening.ps1
#>
[CmdletBinding()]
param([string] $Root)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Root) { $Root = Join-Path $PSScriptRoot '../..' }
Import-Module (Join-Path $PSScriptRoot 'CiLint.psm1') -Force

$files = @(@('workflows', 'actions') | ForEach-Object { Join-Path $Root ".github/$_" } | Where-Object { Test-Path $_ } |
        ForEach-Object { Get-ChildItem -Path $_ -Recurse -File -Include '*.yml', '*.yaml' })
$problems = @($files | ForEach-Object { Get-WorkflowProblem -Path $_.FullName })
foreach ($problem in $problems) { Write-Output "::error title=Workflow hardening::$problem" }
if ($problems.Count) { exit 1 }
Write-Output "$($files.Count) workflow and action file(s) pass the hardening rules."
