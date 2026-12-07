<#
.SYNOPSIS
    Fails when a commit of a pull request does not follow Conventional Commits (merge commits are exempt).

.DESCRIPTION
    Checks every non-merge commit reachable from -Head but not from -Base with the rules of CiLint.psm1
    (Get-CommitMessageProblem), reports each offending commit as a GitHub error annotation, and writes the verdict
    per commit to the job summary when there is one. Needs the history of both commits (fetch-depth: 0).

.EXAMPLE
    ./Assert-ConventionalCommits.ps1 -Base origin/main -Head HEAD
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Base,
    [Parameter(Mandatory)] [string] $Head
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'CiLint.psm1') -Force

$commits = @(git rev-list --no-merges --reverse "$Base..$Head")
if ($LASTEXITCODE) { throw "git rev-list $Base..$Head failed." }

$rows = @()
$failed = 0
foreach ($sha in $commits) {
    $message = (@(git log -1 --format=%B $sha) -join "`n").TrimEnd()
    if ($LASTEXITCODE) { throw "git log $sha failed." }
    $header = ($message -split "`n")[0]
    $problem = Get-CommitMessageProblem -Message $message
    $short = $sha.Substring(0, 9)
    $cell = $header -replace '\|', '\|'
    if ($problem) {
        $failed++
        Write-Output "::error title=Commit lint ($short)::$problem"
        $rows += "| ``$short`` | $cell | $($problem -replace '\|', '\|') |"
    }
    else {
        Write-Output "ok   $short $header"
        $rows += "| ``$short`` | $cell | ok |"
    }
}

if ($env:GITHUB_STEP_SUMMARY) {
    $summary = @(
        '### Commit lint'
        ''
        "$($commits.Count) commit(s) checked (merge commits are exempt), $failed failed. The rules are in CONTRIBUTING.md."
        ''
        '| Commit | Header | Verdict |'
        '| --- | --- | --- |'
    ) + $rows
    $summary -join "`n" | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}

if ($failed) {
    Write-Output "$failed of $($commits.Count) commit(s) do not follow Conventional Commits. Reword them (git rebase -i) and force-push the branch."
    exit 1
}
Write-Output "All $($commits.Count) commit(s) follow Conventional Commits."
