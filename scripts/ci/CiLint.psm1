<#
.SYNOPSIS
    The rules of the lint workflow: Conventional Commits for commit messages, and the hardening rules for GitHub
    workflows and composite actions. Each function returns problem descriptions; none means the input passes.
#>

Set-StrictMode -Version Latest

# The Conventional Commits types this repository uses; the release notes group commits by them.
$script:CommitTypes = @('build', 'chore', 'ci', 'docs', 'feat', 'fix', 'perf', 'refactor', 'revert', 'style', 'test')
$script:MaxHeaderLength = 100

function Get-CommitMessageProblem {
    <#
    .SYNOPSIS
        Returns why a commit message does not follow Conventional Commits, or nothing when it does.
    .DESCRIPTION
        The header is "type(scope)!: subject" with a known lowercase type, an optional non-empty scope, an optional
        "!" for a breaking change, and a non-empty subject; at most 100 characters. A body is separated from the
        header by a blank line. Git's own revert header ('Revert "..."') is accepted. Merge commits are the caller's
        to skip.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)] [AllowEmptyString()] [string] $Message)

    $lines = @($Message -replace "`r", '' -split "`n")
    $header = $lines[0]

    if ($header -match '^(fixup|squash|amend)! ') {
        return "'$header' is a $($Matches[1])! commit: squash it into the commit it fixes before merging."
    }
    if ($header.Length -gt $script:MaxHeaderLength) {
        return "The header is longer than $script:MaxHeaderLength characters ($($header.Length))."
    }
    if ($lines.Count -gt 1 -and $lines[1].Trim() -ne '') {
        return 'The header must be followed by a blank line before the body.'
    }
    if ($header -cmatch '^Revert ".+"$') {
        return $null
    }
    if ($header -cnotmatch '^(?<type>[a-z]+)(\((?<scope>[a-z0-9][a-z0-9._/-]*)\))?!?: \S') {
        return "'$header' does not follow Conventional Commits: 'type(scope): subject', e.g. 'fix(service): ...'."
    }
    if ($script:CommitTypes -cnotcontains $Matches.type) {
        return "'$header' has an unknown type '$($Matches.type)'; use one of: $($script:CommitTypes -join ', ')."
    }
    return $null
}

function Get-WorkflowProblem {
    <#
    .SYNOPSIS
        Returns the hardening problems of a GitHub workflow or composite action file.
    .DESCRIPTION
        - Every "uses:" of a remote action names a full 40-character commit SHA (a docker image a sha256 digest);
          local actions ("./...") are fine.
        - Every job of a workflow declares its own "permissions:" (an empty map is fine), so no job inherits more
          than it needs when a workflow grows.
        - No workflow runs on pull_request_target, and a workflow that pull requests trigger uses no secret but
          GITHUB_TOKEN.
        The checks read the file line by line and expect the repository's two-space YAML layout.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)] [string] $Path)

    $name = Split-Path -Leaf $Path
    $lines = @(Get-Content -LiteralPath $Path)
    # Comments carry the version tags of pinned actions, and must not count as uses, triggers or secrets.
    $code = @($lines | ForEach-Object { $_ -replace '(^|\s)#.*$', '' })

    for ($i = 0; $i -lt $code.Count; $i++) {
        if ($code[$i] -match '^\s*(-\s+)?uses:\s*[''"]?(?<ref>[^\s''"]+)') {
            $ref = $Matches.ref
            $pinned = $ref.StartsWith('./') -or
                $ref -match '^docker://[^@\s]+@sha256:[0-9a-f]{64}$' -or
                $ref -match '^[^./@\s][^@\s]*@[0-9a-f]{40}$'
            if (-not $pinned) {
                "${name}:$($i + 1): '$ref' is not pinned to a full commit SHA (add the version as a comment)."
            }
        }
    }

    $jobsLine = [array]::IndexOf($code, 'jobs:')
    if ($jobsLine -ge 0) {
        $job = $null
        $declared = $false
        $end = $code.Count
        for ($i = $jobsLine + 1; $i -le $end; $i++) {
            $line = if ($i -lt $end) { $code[$i] } else { '' }
            $isTopLevel = $i -eq $end -or $line -match '^\S'
            $jobMatch = [regex]::Match($line, '^  (?<job>[A-Za-z0-9_-]+):\s*$')
            if ($isTopLevel -or $jobMatch.Success) {
                if ($job -and -not $declared) {
                    "${name}: job '$job' does not declare its permissions (add a permissions: map to the job)."
                }
                if ($isTopLevel) { break }
                $job = $jobMatch.Groups['job'].Value
                $declared = $false
            }
            elseif ($line -match '^    permissions:') {
                $declared = $true
            }
        }
    }

    $triggers = @()
    $onLine = -1
    for ($i = 0; $i -lt $code.Count; $i++) {
        if ($code[$i] -match '^(on|"on"|''on''):\s*(?<inline>.*)$') { $onLine = $i; $triggers += $Matches.inline; break }
    }
    if ($onLine -ge 0) {
        for ($i = $onLine + 1; $i -lt $code.Count -and $code[$i] -notmatch '^\S'; $i++) { $triggers += $code[$i] }
    }
    $on = $triggers -join "`n"
    if ($on -match '\bpull_request_target\b') {
        "${name}: runs on pull_request_target, which gives fork code a write token and the secrets; use pull_request."
    }
    elseif ($on -match '\bpull_request\b') {
        for ($i = 0; $i -lt $code.Count; $i++) {
            if ($code[$i] -match 'secrets\.(?!GITHUB_TOKEN\b)\w+|secrets:\s*inherit') {
                "${name}:$($i + 1): a workflow that pull requests trigger uses a secret ('$($Matches[0])')."
            }
        }
    }
}

Export-ModuleMember -Function Get-CommitMessageProblem, Get-WorkflowProblem
