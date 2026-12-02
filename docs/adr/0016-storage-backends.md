# 0016. Storage backends

- Status: Accepted
- Date: 2026-12-02

## Context

Repositories live on local and external disks, NAS shares and, later, cloud storage. The engine needs a single interface it can write to regardless of where the repository lives.

## Decision

- Core defines `IStorageBackend`, a minimal object API:
  - put-if-absent
  - get and range-get
  - list
  - delete
  - atomic rename, where the backend supports it
- **v1:** local and external disks, and SMB/NAS shares.
- **M5:** **Azure Blob Storage**.
- S3-compatible storage may come later; it is not committed.
- Uploads are resumable. Packs already written survive an interrupted run and are not uploaded again.

## Consequences

- The fault-injection test backend ([0018](0018-quality-and-observability.md)) is just another `IStorageBackend`.
