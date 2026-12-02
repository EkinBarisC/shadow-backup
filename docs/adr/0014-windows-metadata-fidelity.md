# 0014. Windows file metadata and special files

- Status: Accepted
- Date: 2026-12-02

## Context

Windows files carry more than their contents: timestamps, attributes, links, ACLs and alternate data streams. Some files also need special handling: cloud placeholders that are not stored locally, EFS-encrypted files and locked files. Each of these needs an explicit backup and restore rule.

## Decision

| Item | Backup | Restore |
|---|---|---|
| Timestamps (created, modified, accessed) and attributes | Stored | Applied |
| Symlinks and junctions | Stored as links, never followed | Recreated as links |
| NTFS ACLs (security descriptors) | Stored | Not applied by default; optional, admin only ([0008](0008-security-model.md)) |
| Alternate data streams (e.g. `Zone.Identifier`) | Stored | Applied |
| Cloud placeholders not hydrated locally (OneDrive, Dropbox…) | **Skipped by default**, reported as a warning; opt-in setting | — |
| EFS-encrypted files | Skipped with a warning in v1 | — |
| Locked files | Read from the VSS snapshot ([0010](0010-vss-interop-library.md)) | — |

Any skipped item marks the run as **completed with warnings**. The run details list every affected file.

## Consequences

- A backup never triggers mass downloads from cloud storage.
- Restoring onto another machine does not fight foreign ACLs by default.
