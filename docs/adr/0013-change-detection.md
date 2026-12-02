# 0013. Change detection via parent snapshot; USN journal later

- Status: Accepted
- Date: 2026-12-02

## Context

On every run, the legacy app re-hashed every source file, which read the full data size each time. It also re-extracted the entire backup chain to compute deltas.

## Decision

- **v1:** compare each file with its entry in the plan's **parent snapshot**: size, last-write time, change time and NTFS file ID.
  - Unchanged files reuse the parent's chunk list without being read.
  - Changed or new files are chunked, and deduplication avoids storing unchanged chunks.
  - Directory enumeration still walks the tree. An `IChangeSource` abstraction isolates this step.
- **Later milestone (M6):** an `IChangeSource` built on the NTFS **USN Change Journal** skips the directory walk entirely. It falls back to a full scan when the journal has wrapped or been reset.

## Consequences

- Typical incremental runs read only the files that changed.
- A "re-read everything" option exists for users who don't trust timestamps.
