# Contributing to Shadow Backup

Shadow Backup is a Windows backup tool built on .NET 10. Read [CONTEXT.md](CONTEXT.md) for the domain language and
[the ADRs](docs/adr/README.md) for the decisions behind the design. The CI quality gates come from
[ADR 0018](docs/adr/0018-quality-and-observability.md).

## Build

You need Windows 10 version 2004 (build 19041) or later, x64 or ARM64, and the .NET SDK that
[global.json](global.json) names (any later feature band of the same major works).

```powershell
dotnet restore ShadowBackup.slnx --locked-mode
dotnet format ShadowBackup.slnx --verify-no-changes --no-restore
dotnet build ShadowBackup.slnx --configuration Release --no-restore
```

Warnings are errors, the .NET analyzers are on and `dotnet format` must have nothing to change: CI runs exactly
these three commands (`.github/actions/build`).

### Package versions and lock files

Versions live in [Directory.Packages.props](Directory.Packages.props) (central package management), and every
project commits its `packages.lock.json`. CI restores in locked mode, so a package change that leaves a lock file
behind fails the "Restore (locked)" step. After adding, removing or updating a package:

```powershell
dotnet restore ShadowBackup.slnx --force-evaluate
```

and commit every changed `packages.lock.json` together with the change.

Dependabot's NuGet updates regenerate the lock files themselves. If one of its PRs still fails "Restore (locked)",
check out its branch, run the command above, commit the lock files as `build(deps): update the lock files` and push.
Dependabot no longer rebases a PR that has someone else's commit, so comment `@dependabot recreate` instead if the
PR later needs a fresh start.

## Test

Tests use xUnit v3 on Microsoft.Testing.Platform. Run them in Release after a build, the way CI does:

```powershell
dotnet test --solution ShadowBackup.slnx --configuration Release --no-build --max-parallel-test-modules 1
```

Some behaviour depends on who runs it, so the tests run in **two legs**:

- **Elevated leg:** run the command from an elevated (administrator) terminal. This leg runs the tests that need
  administrator rights: Volume Shadow Copy, SMB shares, backup and restore privileges, the crash-consistency suite.
- **Non-elevated leg:** run the command from an ordinary terminal as a standard user (an account that is not in
  Administrators). This leg runs the tests that check what a standard user may and may not do.

A role-dependent test skips itself in the other leg with a message saying which leg it runs in (`Elevation.Required`,
`Elevation.MustNotBe` in `tests/Shared`), so one local run never fails for the wrong role; run both legs before a
change that touches authorization. In CI each leg fails if a test meant for it skipped
([scripts/ci/Assert-TestLeg.ps1](scripts/ci/Assert-TestLeg.ps1)). The CI non-elevated leg runs its test host as a
local standard user created for that run on the runner ([scripts/ci/Invoke-AsStandardUser.ps1](scripts/ci/Invoke-AsStandardUser.ps1));
never run that script on your own PC. A failed run uploads its test results, coverage and service logs as an artifact.

The installer tests install the MSI on the machine they run on: they run only in CI and skip locally unless you opt in
explicitly. Do not opt in on a PC you care about.

To run the service and the app from a checkout, see [scripts/dev-setup.ps1](scripts/dev-setup.ps1).

## Commit messages: Conventional Commits

Every commit follows [Conventional Commits](https://www.conventionalcommits.org/en/v1.0.0/); the release notes and the
changelog are generated from them.

```
type(scope)!: subject

Optional body, after a blank line.
```

- **type** is one of `build`, `chore`, `ci`, `docs`, `feat`, `fix`, `perf`, `refactor`, `revert`, `style`, `test`.
- **scope** is optional, lowercase, and names the part that changed, e.g. `service`, `app`, `cli`, `core`, `vss`,
  `windows`, `dev-setup`, `deps`.
- **!** marks a breaking change; explain it in the body or a `BREAKING CHANGE:` footer.
- The header (first line) is at most 100 characters.
- Git's own revert header (`Revert "feat(cli): ..."`) is accepted. `fixup!` and `squash!` commits are not: squash
  them before the PR merges.
- Merge commits are exempt.

The **commit-lint** check checks every commit of a pull request and lists the offending ones in its job summary. To
fix one, reword it (`git rebase -i`, `reword`) and force-push your branch. The rules are in
[scripts/ci/CiLint.psm1](scripts/ci/CiLint.psm1).

## Workflows

The workflows are part of the supply chain, so **workflow-lint** enforces for every file in `.github/workflows` and
`.github/actions`:

- every remote action is pinned to a full commit SHA, with its version as a comment
  (`uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1`); local actions (`./.github/actions/...`)
  are fine;
- every job declares its own `permissions:`, with the least it needs (most need `contents: read` only);
- no workflow runs on `pull_request_target`, and no workflow that pull requests trigger uses a secret other than
  `GITHUB_TOKEN`. Secrets belong to workflows that only trusted events start (tags, `main`, manual runs).

Dependabot ([.github/dependabot.yml](.github/dependabot.yml)) keeps the pins current: weekly, grouped PRs for the
NuGet packages, the .NET SDK in `global.json` and the GitHub Actions.

## Checks and branch protection

Every pull request runs:

| Workflow | Check | What it proves |
| --- | --- | --- |
| ci | `ci (x64)`, `ci (arm64)`, `ci (x64, standard user)`, `ci (arm64, standard user)` | Build, format, all tests, both legs, both architectures; coverage in the job summary |
| codeql | `codeql (csharp)`, and the `CodeQL` code scanning result | No new security alert in C# |
| lint | `commit-lint` | Every commit follows Conventional Commits |
| lint | `workflow-lint` | Workflows and actions are pinned and least-privileged |

`main` is protected. The maintainer sets this up in the repository settings (Settings, Rules, Rulesets, a branch
ruleset targeting the default branch); it is not configured from this repository's files:

- **Require a pull request before merging** (no direct pushes to `main`).
- **Require status checks to pass**, and require branches to be up to date before merging. Required checks:
  - both CI legs on both architectures: `ci (x64)` and `ci (arm64)` (the elevated leg), `ci (x64, standard user)` and
    `ci (arm64, standard user)` (the non-elevated leg);
  - `codeql (csharp)`;
  - `commit-lint`;
  - `workflow-lint`.
- **Require code scanning results** from CodeQL (alerts of high severity or above block the merge).
- **Block force pushes** and **restrict deletions**.
- Apply the rules to administrators too (no bypass list).

A check appears in the settings' list only after it has run once on the repository, so add a check there after its
workflow has run on a pull request.
