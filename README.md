# Shadow Backup

Encrypted, deduplicating, versioned backup for Windows. Think of it as Time Machine for a PC, built on .NET 10.

![A backup, a change, a second backup that adds only the change, then a deleted file restored and the repository verified, with the shadow-backup CLI](docs/images/demo.gif)

## What it does

- **Backs up your folders** to an external disk or a NAS / SMB share, on a schedule, when a backup drive is plugged in,
  or after a missed run. A Windows service runs the backups, even when nobody is signed in.
- **Every snapshot is complete.** Content-defined chunking and deduplication make each run cheap (above, the second
  backup adds 1.4 KiB), and there are no fragile incremental chains: any snapshot restores on its own.
- **Always encrypted:** AES-256-GCM, with a password protected by Argon2id and a printable recovery key.
- **Consistent snapshots of open files** through Volume Shadow Copy.
- **Restore** any file or folder from any point in time: a timeline, search across snapshots and per-file history.
- **An app, a tray icon and a CLI.** The app (English and Turkish) sets up plans and restores; the tray icon shows
  the status and runs in progress and tells you about problems; the `shadow-backup` CLI does everything from a
  script, and its `--offline` mode opens a repository on a PC without Shadow Backup installed.
- **Proven robust:** a crash-consistency suite cuts the power at random points of every operation (below).
- **Shared PCs work:** each user sees and restores only their own backups, and the service never lets anyone read
  through it what Windows would not let them read ([threat model](docs/threat-model.md)).

It needs Windows 10 version 2004 (build 19041) or later, or Windows 11, on x64 or ARM64. Nothing else: the .NET
runtime is included.

## Install

### With the MSI

1. Download `ShadowBackup-<version>-x64.msi` (or `-arm64.msi` for an ARM PC) from the
   [latest release](https://github.com/EkinBarisC/shadow-backup/releases/latest).
2. [Verify the download](#verify-the-download) (recommended while releases are unsigned, see below).
3. Run it and approve the administrator prompt. The installer refuses, before changing anything, on an older Windows
   or on the other architecture's PC.
4. **Sign out of Windows and back in** when the finish page asks you to: the installer added you to the
   "Shadow Backup Users" group, which applies at your next sign-in. Shadow Backup then starts in the notification
   area; open it, and its setup wizard walks you through your first backup plan.

For a scripted install: `msiexec /i ShadowBackup-1.0.0-x64.msi /qn`. Add `UPDATECHECK=0` for a PC that must make no
outbound requests ([PRIVACY.md](PRIVACY.md)).

### With winget

```powershell
winget install EkinBarisC.ShadowBackup
```

winget installs the MSI for your PC's architecture machine-wide (it asks for elevation once), and
`winget upgrade EkinBarisC.ShadowBackup` installs a newer one in place. Each release reaches winget once its manifest
has been accepted into the winget community repository, which can take a few days after the release.

### Unsigned releases and SmartScreen

Releases are not code-signed yet: code signing through the SignPath Foundation is planned once the project qualifies
([ADR 0017](docs/adr/0017-distribution-licensing-updates.md)). Until then, your browser may say the file is not
commonly downloaded, and running the MSI shows **"Windows protected your PC"** with an unknown publisher. If you have
verified the download, choose **More info**, then **Run anyway**.

### Verify the download

Every release has a `SHA256SUMS` file listing the SHA-256 of each asset, and a GitHub build provenance attestation for
each file, which proves it was built by this repository's release workflow from the tagged commit.

```powershell
# The hash must equal the file's line in SHA256SUMS.
(Get-FileHash ShadowBackup-1.0.0-x64.msi -Algorithm SHA256).Hash
Get-Content SHA256SUMS

# With the GitHub CLI: checks the attestation.
gh attestation verify ShadowBackup-1.0.0-x64.msi --repo EkinBarisC/shadow-backup
```

### The portable CLI

Each release also has `shadow-backup-cli-<version>-win-x64.zip` and `-win-arm64.zip`: the CLI alone, for disaster
recovery on a PC without Shadow Backup. Extract it anywhere and use `--offline` with your repository's folder and
password (or recovery key):

```powershell
.\shadow-backup.exe snapshots --offline --repo E:\Backups
.\shadow-backup.exe restore --offline --repo E:\Backups <snapshot> --target C:\Restored
```

## What install, upgrade and uninstall touch

**Install** (per machine, for every user of the PC):

- `C:\Program Files\Shadow Backup`, with the service, the app and the CLI each in its own folder (`Service`, `App`,
  `CLI`), each with its own .NET runtime; the license and third-party notices beside the app.
- The **ShadowBackup** service: LocalSystem, automatic start, restarted after a crash (after 1 minute, 1 minute, then
  5 minutes), started at the end of the install.
- The "Shadow Backup" event source in the Windows Application log.
- The local group **Shadow Backup Users**, created if missing, with the account that ran the install added. Only its
  members (and administrators) can use the service; add other accounts in Computer Management, or with
  `Add-LocalGroupMember -Group "Shadow Backup Users" -Member <account>` from an elevated prompt (it applies at
  that account's next sign-in).
- The `CLI` folder on the system `PATH`, so `shadow-backup` works in any new terminal.
- A Start menu shortcut, and an entry in **Settings → Apps** with the version, publisher and icon (repair and
  uninstall; no modify).
- A machine-wide sign-in entry (`HKLM\...\CurrentVersion\Run`, `ShadowBackup`) that starts the app in the tray at
  every user's sign-in. Each user can turn that off for themselves in the app's Settings, without affecting anyone
  else.

The service creates its state folder, `C:\ProgramData\ShadowBackup` (the database, index cache, stored keys and
logs), when it first starts, readable only by SYSTEM and Administrators. Its `Updates` folder, where Update now keeps
the downloaded MSI and the installer's log, is the exception: users may read it, but only SYSTEM and Administrators
can change it. Each user's app keeps its settings and logs in `%LocalAppData%\ShadowBackup`.

**Upgrade** (a newer MSI, Update now in the app, or `winget upgrade`): in place. Your plans, repositories, stored keys
(plans keep running without asking for the password), run history, group membership, update-check setting and
start-at-sign-in choice are kept. A backup running at that moment ends as Interrupted, and the next backup runs as
usual. An older MSI refuses to install over a newer version; to go back, uninstall first (your data is kept).
**Repair** (Settings → Apps) puts back missing program files and the service registration.

**Uninstall** (Settings → Apps) removes the program folder, the service, the event source, the `PATH` entry, the
shortcut, the sign-in entry and the Settings → Apps entry. It **keeps** what is yours, so reinstalling picks up
where you left off: the state folder (plans, registered repositories and their stored keys, run history, logs), the
"Shadow Backup Users" group and its members, and your repositories.

### Removing everything by hand

After uninstalling, from an elevated PowerShell:

```powershell
# The service's state: plans, registrations, stored keys, run history, index cache, logs, downloaded updates.
Remove-Item -Recurse -Force "$env:ProgramData\ShadowBackup", "$env:ProgramData\Vss.Net"
# The group (its members lose nothing else).
Remove-LocalGroup -Name "Shadow Backup Users"
```

And as each user who used the app:

```powershell
Remove-Item -Recurse -Force "$env:LOCALAPPDATA\ShadowBackup"
Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run' -Name ShadowBackup -ErrorAction SilentlyContinue
```

Your **repositories** are your backups: delete a repository's folder on its disk or share only if you no longer need
anything in it. Without the state folder a repository still opens with its password or recovery key, on this PC or
any other.

## Architecture

![Architecture: the app, the tray and the CLI talk to the LocalSystem service over a named pipe; the service runs the engine, VSS, the scheduler and the update check, and writes encrypted repositories to disks and SMB shares](docs/images/architecture.svg)

- **ShadowBackup.Service** (LocalSystem) owns everything: the engine, VSS, the scheduler and triggers, the SQLite
  state and the index cache, the stored keys, and the daily update check. It authorizes every call against the
  caller's identity ([ADR 0007](docs/adr/0007-process-architecture.md), [ADR 0008](docs/adr/0008-security-model.md)).
- **The app** (WinUI 3) and **the CLI** run as the user and talk to it with gRPC over a named pipe. The app's tray
  icon shows the status and the service's notifications as toasts.
- **The engine** (`ShadowBackup.Core`) implements the [repository format](docs/format.md): FastCDC chunks,
  deduplication by keyed Blob IDs, zstd, AES-256-GCM, packs, indexes and snapshots, on a minimal storage backend
  API (local disk and SMB today).
- **Updates:** the service checks GitHub Releases once a day; the app's **Update now** downloads the MSI through the
  service, which verifies its checksum, and runs it with your consent. Nothing installs silently.

## Benchmarks

From the BenchmarkDotNet suite on a laptop with an AMD Ryzen 7 7840HS (8 cores), 32 GB RAM and an NVMe SSD, Windows 11
x64, .NET 10.0.9 ([all figures, the data sets and how to run them](docs/benchmarks.md)):

| | Throughput |
|---|---:|
| Backup of 256 MiB (1,538 files, mixed content) into a new repository | 828 MiB/s |
| Restore of the same 256 MiB | 128 MiB/s |
| Chunking (FastCDC) | 1,945 MiB/s |
| Blob IDs (HMAC-SHA256) | 2,339 MiB/s |
| Compression (zstd, level 3) | 884 MiB/s |
| Encryption (AES-256-GCM) | 4,643 MiB/s |

The end-to-end figures keep the repository in memory so the destination's speed does not dominate; a real backup is
bound by the disk or the network it writes to.

## Crash consistency

A backup tool is only as good as what is left after the worst moment. The crash-consistency suite
([CrashConsistencyTests](tests/ShadowBackup.Core.Tests/CrashConsistencyTests.cs)) runs backup, forget, prune and a
password change against a fault-injecting storage backend. For each, it injects a failure or a power cut at a random
storage operation, then checks that:

- the repository verifies, structure and data;
- every snapshot it holds restores byte for byte, and the last committed one always survives;
- running the operation again finishes the job;
- prune removes whatever the interrupted run left behind.

It runs again through the retrying wrapper the SMB backend uses, where transient faults must be ridden out. Runs are
deterministic per seed (set `SHADOW_BACKUP_FAULT_SEED` to try others), and the suite runs in CI on every pull request,
on x64 and ARM64, alongside the rest of the tests ([ADR 0018](docs/adr/0018-quality-and-observability.md)).

## Security

The [threat model](docs/threat-model.md) covers it in full. In short:

- **Your backups are encrypted, always.** Someone with your backup disk or share sees only sizes and timing; changing
  anything is detected. The password or the recovery key opens the repository on any PC; lose both and the data is
  gone, by design.
- **The service is not a way around Windows permissions.** It runs as LocalSystem, but each user sees only their own
  plans and snapshots, every backup for a standard user is checked file by file against what that user may read, and
  restores write only where the user could write.
- **Stored keys** (for unattended runs) are DPAPI-protected in a folder only SYSTEM and Administrators can open.
- **Updates** come only from this repository's GitHub Releases over HTTPS, are checked against the release's
  `SHA256SUMS`, and are installed only after you approve the administrator prompt.

Known limitations: releases are not code-signed yet; every member of Shadow Backup Users sees the names and locations
of registered repositories; administrators of the PC are unrestricted.

Report a vulnerability privately as [SECURITY.md](SECURITY.md) describes. Shadow Backup has no telemetry; the update
check is its only outbound request and can be turned off ([PRIVACY.md](PRIVACY.md)).

## Documentation

- [Threat model](docs/threat-model.md), [security policy](SECURITY.md) and [privacy statement](PRIVACY.md)
- [Domain language](CONTEXT.md)
- [Architecture decision records](docs/adr/README.md)
- [Repository format v1 (normative)](docs/format.md)
- [Benchmarks](docs/benchmarks.md)
- [Roadmap](docs/roadmap.md)
- [Contributing: build, tests, commit messages, checks and releases](CONTRIBUTING.md)

The original 2024 implementation is archived under the [`legacy`](../../tree/legacy) tag and branch.

## License

[MIT](LICENSE)
