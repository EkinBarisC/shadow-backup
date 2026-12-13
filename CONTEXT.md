# Shadow Backup — Domain Language

The ubiquitous language for code, docs, UI copy and issues. If a term here and a name in the code disagree, one of them is a bug.

## Core storage

| Term | Meaning |
|---|---|
| **Repository** | An encrypted, deduplicating store of backup data at a **Destination**. It holds packs, indexes, snapshots, keys and locks. One repository can serve many plans. |
| **Destination** | Where a repository physically lives: a local or external disk, an SMB share, or later Azure Blob. Accessed through a **Storage backend**. |
| **Storage backend** | `IStorageBackend`: the minimal object API (put-if-absent, get, range-get, list, delete) that the engine uses to talk to a destination. |
| **Master key** | Random secret that every repository key is derived from. It never leaves memory unwrapped, except as DPAPI-protected material in the service store. |
| **Key file** | A copy of the master key wrapped by a key derived with Argon2id from either the **password** or the **recovery key**. |
| **Recovery key** | A one-time-shown, printable secret that can unwrap the master key when the password is lost. |
| **Blob** | A unit of stored content, identified by its **Blob ID**. Two kinds: a **data blob** (a file chunk) and a **tree blob** (a directory listing). |
| **Chunk** | A content-defined slice of a file produced by the **chunker** (FastCDC). Every chunk becomes one data blob. |
| **Blob ID** | HMAC-SHA256 of the blob's plaintext, keyed per repository. Equal content gives an equal ID, which is how deduplication happens. |
| **Pack** | A ~32 MiB file holding many encrypted blobs plus an encrypted header that lists them. It is the unit of upload. |
| **Index** | Files mapping Blob ID → (pack, offset, length). Indexes let the engine find a blob without reading every pack. |
| **Tree** | A directory listing, stored as a tree blob. It contains **Nodes**. |
| **Node** | One entry in a tree: a file, directory, symlink or junction, with its metadata and either its content blob IDs or a subtree ID. |
| **Snapshot** | An immutable, point-in-time record: a root tree plus metadata (time, plan, host, owner, parent). It can always be restored on its own. |
| **Parent snapshot** | The previous snapshot of the same plan. It is used for change detection and never needed for restore. |
| **Repository usage** | What a repository takes on its destination (its files' bytes), the **logical size** of the snapshots a caller may see (their files' sizes, each distinct content counted once), and the destination's free and total space. Measured after each backup, forget and prune; a destination with less than 10% free is **nearly full**. |
| **Lock** | A file in the repository that marks an operation in progress. A shared lock is taken by backup; an exclusive lock is taken by prune. |

## Operations

| Term | Meaning |
|---|---|
| **Run** | One execution of a plan, a manual action or a **Maintenance run**. It has an outcome: **Succeeded**, **Completed with warnings**, **Failed**, **Cancelled**, **Interrupted** or **Skipped**. The service keeps each run, with every warning, in its run history. |
| **Skipped** | The outcome of a scheduled run that a **Condition** held back (for example on battery). It is recorded once, with the reason, and the run starts when the condition allows it. |
| **Interrupted** | The status of a run the service could not finish because it stopped in the middle (a shutdown, a crash or a power loss). A crashed run is marked Interrupted when the service starts again. The next backup reuses the data the interrupted run already stored. |
| **Backup** | A run that produces a new snapshot. |
| **Restore** | Writing the contents of a snapshot (or part of one) to the original or another location. |
| **Conflict policy** | What a restore does when a file already exists at the target: **skip** it, **overwrite** it, or **keep both** (restore under a new name such as `name (1).ext`). |
| **Verify** | Checking repository integrity. *Structural* verify checks that indexes and packs agree. *Data* verify decrypts and authenticates blobs, all of them or a sample. |
| **Retention policy** | The rules (GFS: hourly, daily, weekly, monthly, yearly, plus keep-last-N) that decide which snapshots of a plan are kept. |
| **Forget** | Removing snapshots that fall outside the retention policy. This only deletes snapshot files. |
| **Prune** | Removing data that no snapshot references anymore: it repacks, writes new indexes, and only then deletes. Crash-safe by construction. |
| **Maintenance run** | A prune or verify that the service starts on its own, on the repository's **maintenance schedule** (by default a weekly prune, a weekly structural verify and a monthly data verify of 5% of the packs). It runs at background priority, follows the scheduler's catch-up and conditions, and appears in run history like any other run. The forget that applies a plan's retention policy after each backup that **Succeeded** (not one that completed with warnings, which may have missed files an older snapshot still has) is a run too, recorded with the trigger `retention`. |
| **Destination check** | Asking the service whether a **Destination** can be reached, before a repository is added there ("Test connection"). It reaches the destination as adding would: a local folder as the user, a network share as the service with the share's credentials. The answer is *reachable*, or the reason it is not: not found, access denied, wrong credentials or unreachable. A missing folder whose parent exists counts as reachable, because adding creates it. When reachable it also says what the folder holds (nothing, a repository, or other files) and the destination's free and total space; for a repository, when it was created, how many snapshots it holds and when the newest was written, all read without the password. It only reads, and is not a **Run**: nothing is registered, created or recorded in run history. |
| **Warning** | A non-fatal problem recorded against a run, for example a skipped cloud placeholder or a VSS fallback. Warnings are never silent. |

## Product

| Term | Meaning |
|---|---|
| **Plan** | What to back up (sources and excludes), to which repository, when (triggers), and with what retention. Owned by one user (owner SID). |
| **Ready-made starting point** | A suggestion the Plans screen shows while the user has no plan: one of the setup wizard's source suggestions (a known folder such as Documents or Pictures that exists and holds data) backed up every day, or a folder the user picks backed up every hour. Choosing one opens the plan editor filled in; nothing is saved until the user saves the plan there. |
| **Source** | A folder or file selected for backup within a plan. |
| **Exclude** | A pattern removed from a plan's sources (for example `**\node_modules`). |
| **Trigger** | What starts a run: an interval, a daily or weekly time, drive-connect, or manual. |
| **Catch-up** | Starting a missed scheduled run after boot or resume. |
| **Overdue** | A plan whose last successful backup is older than its schedule's interval plus a grace (1 hour): the shortest interval across its time triggers (an interval trigger's period, a day for daily, the longest gap between the days of a weekly one). Home then says the backup is overdue. A plan without a backup yet, without a time trigger (drive-connect or manual only), or paused, is never overdue. |
| **Condition** | A gate on a trigger, such as not on battery, not on a metered connection for cloud, or when idle. A scheduled run into a repository on a local or external disk also waits while that disk is not connected. **Wait for idle** holds a due scheduled or catch-up run until every session of the plan's owner that sends **Idle reports** has had no keyboard or mouse input for the plan's idle time (10 minutes by default); it starts anyway after the plan's longest wait (4 hours by default), which its run history notes, and at once with a warning when no session of the owner reports. Unlike the other conditions it records no Skipped run: the run waits. Manual, drive-connect and maintenance runs never wait for idle, and a run that started never stops because the user came back. |
| **Service** | `ShadowBackup.Service`, the LocalSystem Windows service that owns the engine, VSS, scheduling and state. |
| **Client** | The GUI (`ShadowBackup.App`) or the CLI (`ShadowBackup.Cli`). Clients talk to the service over gRPC on a named pipe. |
| **Offline mode** | The CLI working on a repository folder in its own process, without the service (`--offline`), exactly as before the service existed. It is for disaster recovery on a PC without the service, and covers every command that works on a repository (init, backup, snapshots, ls, restore, verify, forget, prune, locks, key); commands that only exist in the service (plans, run history, registered repositories, service status) refuse `--offline`. Offline `backup` reads live files without trying VSS unless the CLI runs elevated. Snapshots made offline have no owner, and nothing done offline is recorded in run history. |
| **Tray app** | The GUI running in the notification area of a user's session (one per session; the installed app starts at every user's sign-in unless that user turned it off, and keeps running when its window is closed). Its icon shows the overall status and runs in progress; its menu backs up now, pauses all of the user's plans for an hour or until tomorrow, and resumes them. It shows the user's **toasts** from the service's event feed: run problems, a plan without a successful backup for N days (at most once per plan per day), a drive-connect backup starting and its drive being safe to unplug. An elevated instance runs window-only: no tray, no toasts, no **Idle reports**. |
| **Idle report** | What the **Tray app** tells the service about its session: the session ID and how long it has had no keyboard or mouse input, when it connects, every 30 seconds and as soon as the user comes back. The service runs in session 0 and cannot see input itself. A session counts for the wait-for-idle **Condition** of its account's plans while its tray app's report stream is open. |
| **Shadow Backup Users** | The local Windows group whose members may connect to the service's pipe. Membership only admits a caller; each call is still authorized against the caller's identity, and administrators may connect without it. |
| **Index cache** | The service's local, rebuildable copy of the trees of every registered repository's snapshots (`index.db` beside the state database), so browsing, **search** (names across snapshots, case-insensitive with the Turkish i folded) and **file history** need not read the repository. Trees are stored once by **Blob ID** however many snapshots share them. It is only ever derived from the repository: a snapshot not indexed yet is read from the repository instead (the reply says the index is still building), and a damaged cache is deleted and rebuilt. Each file entry carries a **content fingerprint**, a hash of its chunk list, which is equal for two versions exactly when their content is. |
| **File history** | Every distinct version of one file across the snapshots the caller may see, oldest first. A version is one content (one **content fingerprint**), so a file that changes and later changes back to earlier content has two versions, the first held by both the earlier and the later snapshots. Snapshots without a file at that path are left out. From a version the user can restore it, or open it in its default app: a one-file restore into their own temp folder, then opened, which never touches the current file. |
| **Shadow copy / VSS snapshot** | A Windows Volume Shadow Copy that a run reads from to get a consistent, unlocked view. Not to be confused with a backup **Snapshot**. |
| **Cloud placeholder** | A OneDrive or Dropbox style file whose content is not stored locally. Skipped by default. |
| **Diagnostics bundle** | A zip a user saves from Settings to attach to a support request: the service's environment info (OS, versions, service settings), the state schema version and run records, plus the app's own logs. An administrator's bundle holds every account's runs and the service's logs; a standard user's holds only their own runs. It never holds file contents, passwords, keys, share credentials or DPAPI blobs, and the user sees its file list, with each file's size, before saving it, and can leave any file out. |
| **Update check** | The service asking this repository's GitHub Releases whether a newer version exists: a few minutes after it starts and then once a day on the scheduler's clock, at background priority. It offers only a stable release newer than the running version that has an MSI for the PC's architecture and a `SHA256SUMS` line for it; the offer stays until the running version reaches it. A request sends nothing about the user or the PC (only `User-Agent: ShadowBackup/<version>`), and a failed check is noted in Settings and tried again the next day. An administrator can turn it off for the whole PC (`update_check_enabled`, on by default), and then the service makes no requests at all. Home and Settings show an available update, the tray toasts once per version, and `service status` says "update available". |
| **Release** | A version of Shadow Backup published on this repository's GitHub Releases: a `vX.Y.Z` tag on `main`, built and tested by the release workflow on both architectures and published only after the maintainer approves it. It carries an MSI per architecture, a portable CLI zip per architecture, `SHA256SUMS` over them and a build provenance attestation for each file. A tag with a pre-release suffix (`v1.0.0-rc.1`) makes a pre-release, which the **Update check** never offers. |

## Avoid

- "Version" for a snapshot. Use **Snapshot**.
- "Backup" as a noun for the repository. Use **Repository**.
- "Job" or "task" for a plan. Use **Plan**; one execution of it is a **Run**.
- "Incremental" or "full" as kinds of backup. Every snapshot is complete; deduplication makes it cheap.
