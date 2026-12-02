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
- The README has a threat model section that describes these boundaries.

## Consequences

- Shared PCs with several users behave correctly.
- Every gRPC handler must resolve the caller's identity. A shared authorization layer and tests enforce this.
