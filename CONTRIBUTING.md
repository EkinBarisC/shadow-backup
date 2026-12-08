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

## Releases

A release is a `vX.Y.Z` tag on a commit of `main` (ADR 0017). Pushing the tag starts the **release** workflow
([.github/workflows/release.yml](.github/workflows/release.yml), rules in [scripts/ci/Release.psm1](scripts/ci/Release.psm1)):

1. **prepare** takes the version from the tag (`v1.2.3` is 1.2.3; `v1.2.3-rc.1` is the pre-release 1.2.3-rc.1) and
   refuses, before anything is built, a tag that is not `vMAJOR.MINOR.PATCH[-pre-release]` or whose commit is not
   reachable from `main`.
2. **build** is the ci workflow itself (both architectures, both legs, the installer tests), built with the version
   core: the binaries and the MSI's `ProductVersion` are `1.2.3` (an MSI cannot carry a pre-release). Each
   architecture also names its assets after the full version and checks the portable CLI where nothing is installed:
   `shadow-backup --version`, then `init`, `backup` and `restore` with `--offline`.
3. **assets** writes `SHA256SUMS` (`sha256sum` format) over `ShadowBackup-<version>-x64.msi`,
   `ShadowBackup-<version>-arm64.msi`, `shadow-backup-cli-<version>-win-x64.zip` and
   `shadow-backup-cli-<version>-win-arm64.zip`, and generates the release notes and `CHANGELOG.md` with
   [git-cliff](cliff.toml) from the Conventional Commits since the previous release, grouped by type. Pre-release tags
   do not start a section: their commits count towards the next release.
4. **winget** writes the multi-file [winget](https://learn.microsoft.com/windows/package-manager/) manifest of the
   release ([scripts/ci/Winget.psm1](scripts/ci/Winget.psm1)): package `EkinBarisC.ShadowBackup`, one installer per
   architecture with the release's MSI URL, its SHA-256 and its `ProductCode` (each MSI build has its own),
   `InstallerType: wix`, `Scope: machine`, `UpgradeBehavior: install`, `ElevationRequirement: elevatesSelf`, MIT
   license, the privacy statement ([PRIVACY.md](PRIVACY.md)) and the release notes URL. It checks it with `winget validate` and uploads it as the `winget-manifest`
   artifact. Submitting it to `microsoft/winget-pkgs` is a manual step of the checklist below. A runner without
   winget gets it from the Windows Package Manager's own module, `Microsoft.WinGet.Client`, at the one version
   `Winget.psm1` pins (`Install-WinGetIfMissing`).
5. **publish** waits for the maintainer's approval in the `release` environment. Only then does it make a build
   provenance attestation for each of the five files (a build that is never approved has none), create the GitHub
   Release as a draft (a pre-release when the tag has a pre-release suffix), download its assets back and re-verify
   `SHA256SUMS` and the x64 MSI's attestation (`gh attestation verify`), publish it, and open a pull request updating
   `CHANGELOG.md`.

The MSIs' name is one rule, `ReleaseMsiName` in [Directory.Build.props](Directory.Build.props): the release names its
MSIs by it, the winget manifest links to them by it, and the service's update check offers the MSI it names.

### One-time setup (maintainer)

These are repository settings, not files, so the maintainer makes them:

- **Settings, Environments, New environment `release`:** add yourself under **Required reviewers**, and leave
  **Prevent self-review** off (you approve your own releases). Under **Deployment branches and tags**, choose
  **Selected branches and tags** and add the tag rule `v*.*.*`, so no branch run can deploy to it. The environment
  needs no secrets.
- **Settings, Actions, General, Workflow permissions:** tick **Allow GitHub Actions to create and approve pull
  requests**, or the publish job cannot open the `CHANGELOG.md` pull request.
- **Settings, Code security, Private vulnerability reporting:** enable it, so the reporting link in
  [SECURITY.md](SECURITY.md) works.
- Recommended: a **tag ruleset** (Settings, Rules, Rulesets, New tag ruleset) targeting `v*` that restricts creation,
  update and deletion to the maintainer, so a release tag can be neither made by someone else nor moved.

### Dry run

A pull request that changes the release workflow or its scripts runs the workflow as a dry run, and so does a manual
run (Actions, release, Run workflow; it needs the workflow on `main`). A dry run makes up the version
`<VersionPrefix>-dryrun.<run number>`, reports in a notice whether the commit would be refused, and runs prepare,
build, assets and winget: the version, the refusal check, the asset names, the portable CLI check, `SHA256SUMS`, the
notes and the validated winget manifest are all in the run's summary and artifacts. It never attests, publishes or opens a pull request.

### Release checklist

1. `main` is green and holds everything for the release. Update your checkout: `git switch main; git pull`.
2. Cut a **test pre-release** first, e.g. for 1.0.0:

   ```powershell
   git tag -a v1.0.0-rc.1 -m "v1.0.0-rc.1"
   git push origin v1.0.0-rc.1
   ```

3. Watch the release run (about an hour: the full CI on both architectures). When it waits at **publish**, check the
   summary (version, notes) and approve it under **Review deployments**.
4. Check the pre-release: five assets (two MSIs, two CLI zips, `SHA256SUMS`), notes grouped by commit type, and the
   `docs(changelog)` pull request. Download an asset and verify it:

   ```powershell
   gh release download v1.0.0-rc.1 --repo EkinBarisC/shadow-backup --dir rc
   cd rc
   gh attestation verify ShadowBackup-1.0.0-rc.1-x64.msi --repo EkinBarisC/shadow-backup
   (Get-FileHash ShadowBackup-1.0.0-rc.1-x64.msi -Algorithm SHA256).Hash   # matches its line in SHA256SUMS
   ```

5. By hand, on both architectures (a test PC or VM, never one you care about): install the MSI and check its version
   in Settings, Apps and the app's About; extract the CLI zip on a PC without Shadow Backup and run
   `shadow-backup --version` and an `--offline` restore; walk through the MSI dialogs and the app's update UI.
6. Pull requests opened with the workflow's token do not start other workflows, so close and reopen the changelog pull
   request (or push to its branch) to run its checks, then merge it. For a test pre-release you may close it instead:
   the next release regenerates the whole file.
7. Tag the release itself (`v1.0.0`) on the same or a later `main` commit and repeat steps 3 to 6.
8. Submit the release to winget (final releases only: a pre-release is never submitted). Its manifest points at the
   published release's MSIs, so submit after step 7's release is public. Once, beforehand: fork
   [microsoft/winget-pkgs](https://github.com/microsoft/winget-pkgs) and, in an elevated terminal, run
   `winget settings --enable LocalManifestFiles` on the test PC.

   ```powershell
   # The release run's winget-manifest artifact (Actions, release, the v1.0.0 run).
   gh run download <run id> --repo EkinBarisC/shadow-backup --name winget-manifest --dir winget
   $manifest = 'winget\manifests\e\EkinBarisC\ShadowBackup\1.0.0'
   winget validate --manifest $manifest
   ```

   On a test PC or VM of each architecture without Shadow Backup (Windows Sandbox will not do: it cannot run the
   service's VSS backups), as a standard user: `winget install --manifest $manifest` asks for elevation once,
   installs that architecture's MSI machine-wide (Settings, Apps shows Shadow Backup with the release's version; the
   service runs), and `winget list EkinBarisC.ShadowBackup` finds it. For an upgrade, install the previous release
   the same way first: `winget upgrade --manifest $manifest` upgrades it in place, keeping its plans, repositories
   and settings, exactly like running the newer MSI.

   Then, in your fork of winget-pkgs:

   ```powershell
   git switch -c EkinBarisC.ShadowBackup-1.0.0 origin/master
   New-Item -ItemType Directory -Force manifests\e\EkinBarisC\ShadowBackup
   Copy-Item -Recurse <path to>\winget\manifests\e\EkinBarisC\ShadowBackup\1.0.0 manifests\e\EkinBarisC\ShadowBackup\
   git add manifests/e/EkinBarisC/ShadowBackup/1.0.0
   git commit -m "New version: EkinBarisC.ShadowBackup version 1.0.0"
   git push -u origin EkinBarisC.ShadowBackup-1.0.0
   ```

   Open a pull request against `microsoft/winget-pkgs` `master`, tick its template's checklist, and wait for its
   validation pipeline and a moderator (the first version of a package is reviewed by hand; later versions usually
   merge automatically). If the pipeline reports a problem, fix the manifest's rules in `Winget.psm1` for the next
   release and correct this version's files in the pull request by hand. A day or so after the merge,
   `winget search EkinBarisC.ShadowBackup` finds the new version.
9. A tag that was refused, or a run that failed before publish, published nothing: delete the tag
   (`git push origin :refs/tags/vX.Y.Z`, `git tag -d vX.Y.Z`), fix `main`, and tag again. Delete a test pre-release you
   no longer need on the Releases page.
