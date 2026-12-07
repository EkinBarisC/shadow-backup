# Pester 5 tests for CiLint.psm1, run by the lint workflow: Invoke-Pester -Path scripts/ci -CI
BeforeAll {
    Import-Module (Join-Path $PSScriptRoot 'CiLint.psm1') -Force
}

Describe 'Get-CommitMessageProblem' {
    It 'accepts the Conventional Commits header <_>' -ForEach @(
        'feat(service): daily update check against GitHub Releases'
        'fix: keep the first update check slot on whole seconds'
        'ci: build and test every PR and main push on x64 and ARM64 (M4-01, #62)'
        'refactor(app)!: drop the legacy tray icon'
        'build(deps): Bump the nuget group with 3 updates'
        'ci(deps): Bump actions/checkout from 7.0.0 to 7.0.1'
        'test(dev-setup): share tests reach the PC by names the SMB client answers on'
        'Revert "feat(cli): service update-check on|off"'
    ) {
        Get-CommitMessageProblem -Message $_ | Should -BeNullOrEmpty
    }

    It 'accepts a body after a blank line' {
        $message = "fix(app): a toast shows the window`n`nThe tray hid it.`n`nCo-Authored-By: Someone <a@b.c>"
        Get-CommitMessageProblem -Message $message | Should -BeNullOrEmpty
    }

    It 'rejects <Header> because <Reason>' -ForEach @(
        @{ Header = 'Fix the tray icon'; Reason = 'Conventional Commits' }
        @{ Header = 'update stuff'; Reason = 'Conventional Commits' }
        @{ Header = 'feat:no space after the colon'; Reason = 'Conventional Commits' }
        @{ Header = 'feat: '; Reason = 'Conventional Commits' }
        @{ Header = 'Feat: capitalised type'; Reason = 'Conventional Commits' }
        @{ Header = 'feature: an unknown type'; Reason = "unknown type 'feature'" }
        @{ Header = 'wip: half done'; Reason = "unknown type 'wip'" }
        @{ Header = 'feat(): an empty scope'; Reason = 'Conventional Commits' }
        @{ Header = 'fixup! feat(app): tray'; Reason = 'squash' }
        @{ Header = 'squash! feat(app): tray'; Reason = 'squash' }
        @{ Header = 'feat: ' + ('x' * 100); Reason = 'longer than 100' }
    ) {
        Get-CommitMessageProblem -Message $Header | Should -Match ([regex]::Escape($Reason))
    }

    It 'rejects a body that does not start after a blank line' {
        Get-CommitMessageProblem -Message "feat: one`nsecond line" | Should -Match 'blank line'
    }
}

Describe 'Get-WorkflowProblem' {
    BeforeAll {
        function New-Workflow([string] $Text) {
            $path = Join-Path $TestDrive "$([guid]::NewGuid()).yml"
            Set-Content -LiteralPath $path -Value $Text -Encoding utf8
            $path
        }
    }

    It 'accepts a workflow whose actions are pinned by SHA and whose jobs declare permissions' {
        $path = New-Workflow @'
name: ok
on:
  pull_request:
  push:
    branches: [main]
permissions:
  contents: read
jobs:
  build:
    permissions:
      contents: read
    runs-on: windows-2025
    steps:
      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1
      - uses: ./.github/actions/build
      - uses: github/codeql-action/init@915412ff23e8b7659517e607487dbeae018f2934 # v4.39.5
  lint:
    permissions: {}
    runs-on: ubuntu-24.04
    steps:
      - run: echo "uses: not/an-action@main"
'@
        Get-WorkflowProblem -Path $path | Should -BeNullOrEmpty
    }

    It 'rejects an action used by <Ref>' -ForEach @(
        @{ Ref = 'tag'; Uses = 'actions/checkout@v7' }
        @{ Ref = 'branch'; Uses = 'actions/checkout@main' }
        @{ Ref = 'short SHA'; Uses = 'actions/checkout@3d3c42e' }
        @{ Ref = 'nothing'; Uses = 'actions/checkout' }
        @{ Ref = 'docker tag'; Uses = 'docker://alpine:3.20' }
    ) {
        $path = New-Workflow @"
on: push
jobs:
  a:
    permissions:
      contents: read
    runs-on: ubuntu-24.04
    steps:
      - name: Step
        uses: $Uses
"@
        Get-WorkflowProblem -Path $path | Should -Match ([regex]::Escape("'$Uses' is not pinned"))
    }

    It 'accepts a docker image pinned by digest' {
        $path = New-Workflow @"
on: push
jobs:
  a:
    permissions: {}
    runs-on: ubuntu-24.04
    steps:
      - uses: docker://alpine@sha256:$('a' * 64)
"@
        Get-WorkflowProblem -Path $path | Should -BeNullOrEmpty
    }

    It 'checks the uses of a composite action' {
        $path = New-Workflow @'
name: Build
runs:
  using: composite
  steps:
    - uses: actions/setup-dotnet@v6
'@
        Get-WorkflowProblem -Path $path | Should -Match 'is not pinned'
    }

    It 'rejects a job without its own permissions, even with workflow-level permissions' {
        $path = New-Workflow @'
on: push
permissions:
  contents: read
jobs:
  first:
    permissions:
      contents: read
    runs-on: ubuntu-24.04
    steps:
      - run: echo one
  second:
    runs-on: ubuntu-24.04
    steps:
      - run: echo permissions
'@
        $problems = @(Get-WorkflowProblem -Path $path)
        $problems.Count | Should -Be 1
        $problems[0] | Should -Match "job 'second' does not declare its permissions"
    }

    It 'rejects pull_request_target' {
        $path = New-Workflow @'
on:
  pull_request_target:
jobs:
  a:
    permissions: {}
    runs-on: ubuntu-24.04
    steps:
      - run: echo hi
'@
        Get-WorkflowProblem -Path $path | Should -Match 'pull_request_target'
    }

    It 'rejects a secret in a workflow that pull requests trigger (<Trigger>)' -ForEach @(
        @{ Trigger = "on: [push, pull_request]" }
        @{ Trigger = "on:`n  pull_request:`n    branches: [main]" }
    ) {
        $path = New-Workflow @"
$Trigger
jobs:
  a:
    permissions: {}
    runs-on: ubuntu-24.04
    steps:
      - run: echo `$TOKEN
        env:
          TOKEN: `${{ secrets.SIGNING_KEY }}
"@
        Get-WorkflowProblem -Path $path | Should -Match 'secret'
    }

    It 'allows GITHUB_TOKEN in a pull request workflow and secrets in a tag workflow' {
        $pr = New-Workflow @'
on: pull_request
jobs:
  a:
    permissions:
      contents: read
    runs-on: ubuntu-24.04
    steps:
      - run: gh pr view
        env:
          GH_TOKEN: ${{ secrets.GITHUB_TOKEN }}
'@
        $tag = New-Workflow @'
on:
  push:
    tags: ['v*']
jobs:
  a:
    permissions:
      contents: write
    runs-on: ubuntu-24.04
    steps:
      - run: echo sign
        env:
          KEY: ${{ secrets.SIGNING_KEY }}
'@
        Get-WorkflowProblem -Path $pr | Should -BeNullOrEmpty
        Get-WorkflowProblem -Path $tag | Should -BeNullOrEmpty
    }

    It 'passes on the repository''s own workflows and actions' {
        $root = Resolve-Path (Join-Path $PSScriptRoot '../..')
        $files = @(Get-ChildItem -Path (Join-Path $root '.github') -Recurse -File -Include '*.yml', '*.yaml' |
                Where-Object { $_.FullName -notmatch '[\\/]dependabot\.ya?ml$' })
        $files.Count | Should -BeGreaterThan 0
        $files | ForEach-Object { Get-WorkflowProblem -Path $_.FullName } | Should -BeNullOrEmpty
    }
}
