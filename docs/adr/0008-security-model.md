# 0008. Security model: the service must not be a privilege-escalation oracle

- Status: Accepted
- Date: 2026-12-02

## Context

The service runs as LocalSystem and can read any file. Without checks, a standard user could create a plan that backs up `C:\Windows\System32\config\SAM` or another user's profile, then restore it to a folder they own. That is classic privilege escalation.

## Decision

- **Ownership:** every plan has an **owner SID**. Users see and manage only their own plans and snapshots. Members of Administrators see everything.
- **Plan creation and editing:** when a non-admin creates or edits a plan, the service **impersonates the caller** and checks read access to every source (AccessCheck). Sources the caller cannot read are rejected.
- **Restore:** runs **while impersonating the caller**, so files can only be written where the caller can write. ACLs are not re-applied unless the caller is an administrator.
- **Administrative operations** require membership of Administrators: changing the repository password, deleting a repository, changing service settings.
- **Administrators** are unrestricted and may back up the whole system.
- **Repository registrations are shared:** every member of "Shadow Backup Users" sees every registered repository (its name, ID and path, including UNC targets of share destinations), so a backup can name one. Only the stored keys and share credentials stay secret, and snapshots are still filtered by owner. Do not register a repository whose location itself must stay hidden from other users of the PC.
- The README has a threat model section that describes these boundaries.

## Consequences

- Shared PCs with several users behave correctly.
- Every gRPC handler must resolve the caller's identity. A shared authorization layer and tests enforce this.

## Amendment (2026-12-02): run-time owner checks via S4U

Checking sources only when a plan is saved is not enough. The service reads with `SeBackupPrivilege`, so a standard user's backup could still read anything inside a source that the user cannot read: another user's profile folder under `C:\Users`, a file whose ACL was tightened after the plan was saved, or anything in a manual `backup --repo <name>`, which has no plan to check. So every backup that runs for a standard user is also checked **while it runs**.

- **Read gate:** the backup's per-entry read gate (`BackupRequest.ReadGate`) runs `AccessCheck` for `FILE_GENERIC_READ` on every file, folder and link, the sources too, against the entry's security descriptor. It reads the descriptor at the path the run reads, which is the shadow copy when there is one. A refused entry (a folder with all its contents) is skipped with a warning that names it, and the run completes with warnings. An entry whose descriptor cannot be read is skipped with a warning too. A file system without descriptors (FAT) has no ACLs, so its entries are readable.
- **Which token:**
  - A **manual backup** (`Runs.Backup`) is checked with a copy of the **caller's token**, taken during the call. The run outlives the call, so it needs its own copy.
  - A **plan's backup** (`Plans.Run` now; scheduled runs later) is checked with a token of the **plan owner** obtained by **S4U logon** when the run starts. This works whether or not the owner is logged on. Local accounts use `MSV1_0_S4U_LOGON`; Microsoft accounts are local accounts linked to one, so they use it too. Domain accounts use Kerberos S4U by user principal name.
  - The service reduces both tokens to **identification level**. It can ask who the account is and what it may access, but it never holds a token it could act as the user with.
- **Administrators are not checked.** A manual backup by an elevated caller is not checked (the same rule as everywhere else in this ADR). A plan is not checked when its owner's S4U token has Administrators enabled. S4U is a network logon, so UAC does not filter it. As a result, a plan of an administrator account is unchecked even if the owner saved it from a non-elevated prompt. This is not an escalation: that account can elevate anyway.
- **Fail closed:** if no S4U token can be had for a standard user's plan (the account was deleted, disabled, expired or locked out), the run fails with that reason. It never reads unchecked.

The S4U token was prototyped before this was built. Without `SeTcbPrivilege`, Windows returns an identification token, so the checks run (and are tested) in a non-elevated process for the current account. An elevated test creates a local standard account that has never logged on and checks a plan of that account. We have not yet tried S4U for a Microsoft-account owner or a domain account. The code follows the documented paths for both, but this still needs checking on such a machine.

Its known differences from the user's interactive token:
- It has NETWORK instead of INTERACTIVE and has no logon-session SID. A deny ACE for NETWORK refuses an entry that the user could read interactively, and an allow ACE only for INTERACTIVE does not count. Both are rare on user data, and both err towards reading less.
- Group membership is as of the run, not as of the plan's save. A user removed from a group stops getting that group's files.

Each check costs one extra descriptor read per entry. Run-time checks do not replace the check when the plan is saved. That check still gives the user an immediate error for a source they cannot read at all.
