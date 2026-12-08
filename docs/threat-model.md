# Threat model

What Shadow Backup protects, from whom, where the boundaries are, and what it does not protect against. The decisions
behind it are [ADR 0005](adr/0005-encryption-and-key-management.md) (encryption and keys),
[ADR 0007](adr/0007-process-architecture.md) (processes and the pipe), [ADR 0008](adr/0008-security-model.md)
(authorization) and [ADR 0017](adr/0017-distribution-licensing-updates.md) (distribution and updates). Terms are
those of [CONTEXT.md](../CONTEXT.md). Report a weakness as [SECURITY.md](../SECURITY.md) says.

## System

```
 user's session                         LocalSystem                       elsewhere
 ┌──────────────────────┐   named pipe  ┌────────────────────────┐        ┌──────────────────────────┐
 │ App + tray (user)    │──── gRPC ────▶│ ShadowBackup.Service   │──────▶ │ Destination: disk, SMB   │
 │ CLI (user)           │               │ engine, VSS, scheduler │        │ (encrypted repository)   │
 └──────────────────────┘               │ state in %ProgramData% │──────▶ │ GitHub Releases (HTTPS)  │
                                        └────────────────────────┘        └──────────────────────────┘
```

The service runs as LocalSystem and can read every file on the PC (it backs up with `SeBackupPrivilege` from a VSS
shadow copy). The app, the tray and the CLI run as the signed-in user and have no privileges of their own: every
backup, restore and change goes through the service. The CLI's `--offline` mode opens a repository in its own process
with the user's rights and no service at all.

## Assets

| Asset | Where it lives | Protection |
|---|---|---|
| **Repository contents** (file data, names, metadata, snapshots, indexes) | The destination | AES-256-GCM with keys derived from the master key; Blob IDs are keyed HMACs, so equal content is not recognizable without the key. Only the marker (a repository ID and format version) and the key files are plaintext. |
| **Master key** | Wrapped in the repository's key files; unwrapped only in memory | Key files wrap it with Argon2id (at least 256 MiB, t ≥ 3) over the password or the recovery key. |
| **Password and recovery key** | The user's head, paper or password manager | Never stored by Shadow Backup. The recovery key is shown once. |
| **DPAPI key store** (each registered repository's master key, for unattended runs) | `state.db` in `%ProgramData%\ShadowBackup` | DPAPI LocalMachine scope, plus entropy in the same folder; the folder's ACL allows only SYSTEM and Administrators. |
| **Share credentials** (SMB user name and password) | `state.db` | DPAPI, as the key store. |
| **State database** (plans, sources, registrations, run history) | `%ProgramData%\ShadowBackup` | Folder ACL: SYSTEM and Administrators only. Anything a user could have planted there before the service locked it down is deleted, not trusted. |
| **Index cache** (trees of every registered repository's snapshots: file names, sizes, times) | `index.db` beside `state.db` | Same ACL; served only through per-caller authorization. |
| **Downloaded update** (the MSI that Update now runs elevated) | `%ProgramData%\ShadowBackup\Updates` | Users may read the folder, only SYSTEM and Administrators may change it. |
| **The PC's other files** | Everywhere | The service must not let a user read or write through it what Windows would not let them read or write themselves. |

## Actors

- **A standard user on the same PC**, a member of "Shadow Backup Users". May use the service for their own plans,
  snapshots and restores. Must not gain access to files, snapshots or secrets they could not reach without Shadow
  Backup.
- **Another user of the PC**, not a member. Must not be able to use the service at all.
- **An administrator.** Trusted and unrestricted (below).
- **Someone with access to the destination**: whoever can read or change the disk, the NAS or the share, including
  a thief of the backup disk.
- **A network attacker** between the PC and an SMB share, or on the path to GitHub.
- **A compromised release**: a tampered asset on GitHub Releases, or a release made by someone who took over the
  maintainer's GitHub account or the release pipeline.

## Trust boundaries and mitigations

### The named pipe (user ↔ service) — ADR 0007, ADR 0008

- **Who may connect:** the pipe's ACL grants read/write to "Shadow Backup Users" and to the service account only;
  administrators may connect without membership. Other users cannot open it.
- **No rogue server:** only the service account may create pipe instances, so no client can stand up a second server
  while the service runs. While the service is stopped, a client refuses any pipe not owned by LocalSystem, which no
  standard user can arrange.
- **Every call is authorized** against the caller's identity, taken from the pipe (clients connect at impersonation
  level). Plans, snapshots and runs carry an owner SID; a standard user sees and changes only their own. Changing
  service settings, removing repositories and the update-check switch need an administrator.
- **No privilege-escalation oracle:**
  - Saving a plan checks, while impersonating the caller, that they can read every source.
  - Every backup for a standard user is checked again while it runs: each file and folder is checked with
    `AccessCheck` against the owner's token (the caller's token for a manual backup, an S4U identification token of
    the plan's owner for a plan's backup), and what they cannot read is skipped with a warning. If no token can be had
    the run fails rather than reading unchecked.
  - Restores run while impersonating the caller, so they write only where the caller can write, and ACLs are restored
    only for administrators.
  - Search, browse and file history serve only snapshots the caller may see.

### The LocalSystem service and its state — ADR 0005, ADR 0008

- The state folder's ACL is replaced at every start (SYSTEM and Administrators only); files someone else owns or
  could read are deleted, not trusted. The stored master keys and share credentials are DPAPI-protected on top.
- The diagnostics bundle never contains file contents, passwords, keys, share credentials or DPAPI blobs, and a
  standard user's bundle holds only their own runs.

### The destination — ADR 0005

- Everything but the marker and key files is encrypted and authenticated, so someone with the destination learns
  nothing about the contents beyond sizes, counts and timing, and any change to an object is detected on read and by
  `verify`. Every object's name is the SHA-256 of its bytes, so corruption is visible without the key.
- The key files are the offline attack surface: a thief can try passwords against them. Argon2id with at least
  256 MiB per guess makes that slow, but not impossible for a weak password.
- SMB traffic is protected as Windows' SMB client protects it (signing and encryption as the share negotiates).

### GitHub Releases and the update path — ADR 0017

- **Building:** releases are built only by the release workflow, from a tag reachable from `main`, on GitHub-hosted
  runners, with actions pinned by commit SHA. Publishing waits for the maintainer's approval in a protected
  environment. Every asset has a GitHub build provenance attestation and a line in `SHA256SUMS`.
- **Checking:** the service asks the GitHub API over HTTPS only and sends no identifiers ([PRIVACY.md](../PRIVACY.md)).
  It offers only a stable release newer than the running version whose `SHA256SUMS` lists an MSI for the PC.
- **Downloading:** Update now downloads the MSI into the Updates folder, which standard users cannot write, verifies
  its SHA-256 against `SHA256SUMS`, and deletes it on a mismatch. A file under the MSI's own name there is always a
  verified one, so nothing running as the user can swap it before msiexec runs.
- **Installing:** the app starts msiexec with the normal UAC prompt; the user (or an administrator) consents to every
  update. The service never installs anything on its own.

## Known limitations

- **Releases are not code-signed yet.** SmartScreen warns on download and on running the MSI, and Windows cannot tell
  you who built it. Verify the checksum and the attestation ([README](../README.md#verify-the-download)). Signing
  through SignPath Foundation is planned (roadmap M8).
- **Update integrity rests on HTTPS to GitHub and the release's own checksums** until releases are signed: the MSI and
  `SHA256SUMS` come from the same release, so whoever can publish a release on this repository can publish a matching
  checksum. The service does not check attestations. The UAC consent is the last check, and it shows an unsigned
  publisher.
- **Repository registrations are visible to every member.** Every member of "Shadow Backup Users" sees every
  registered repository's name, ID and path, including the UNC path of a share. Keys and share credentials stay
  secret and snapshots are still filtered by owner. Do not register a repository whose location must stay hidden from
  other users of the PC.
- **The index cache is kept when a repository's key is forgotten.** Forgetting the stored key (`repo forget-key`)
  stops unattended runs, but the cached trees of its snapshots (names, sizes, times; never contents) stay in `index.db`
  until the repository is removed (`repo remove`). They remain readable only to the service and administrators, and
  each caller is still served only their own snapshots.
- **Administrators are unrestricted.** An administrator can read every plan and snapshot, the state folder and, as
  SYSTEM, the DPAPI-protected keys. Shadow Backup does not protect anyone from an administrator of the PC, nor from
  malware running as one.
- **A destination can lose or roll back data.** Encryption detects changes, but someone who can write to the
  destination can delete snapshots, or put back an older copy of the repository. Keep more than one destination for
  what matters.
- **A stolen, unlocked or running PC** gives access to whatever the signed-in user can reach, and an administrator
  account gives access to the stored keys. Use BitLocker and a lock screen; the repositories themselves stay safe on
  another machine without the password or the recovery key.
- **S4U checks** have been tested for local accounts. Microsoft accounts and domain accounts follow the documented
  paths but have not been tested on such machines yet (ADR 0008).
