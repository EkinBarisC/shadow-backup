# 0004. Own content-addressed, deduplicating storage engine

- Status: Accepted
- Date: 2026-12-02

## Context

The legacy design stored a full zip followed by binary delta chains. That is fragile: every restore depends on every earlier link, and integrity cannot be verified. Proven designs (restic, borg, kopia) use content-addressed chunk stores instead.

Wrapping restic was considered and rejected. The goal is a .NET product, and the engine is the most valuable part to own.

## Decision

We write our own engine in C#. It is inspired by restic but not compatible with it.

- **Chunking:**
  - FastCDC content-defined chunking: min 256 KiB, avg 1 MiB, max 8 MiB.
  - The gear table is derived from a per-repository secret, so chunk boundaries do not leak content fingerprints.
- **Chunk IDs:**
  - HMAC-SHA256 of the plaintext, keyed with a repository key (BCL, SHA-NI accelerated).
  - A plain hash would let anyone who holds a file confirm that it is in the repository.
- **Packs:**
  - Chunks are compressed ([0006](0006-compression-zstd.md)), encrypted ([0005](0005-encryption-and-key-management.md)) and appended into ~32 MiB pack files.
  - This avoids millions of small objects on SMB and blob storage.
- **Index:** separate index files map chunk ID → (pack, offset, length).
- **Snapshots:** immutable tree objects that reference chunks. Every snapshot can be restored on its own; there are no delta chains.
- **Write ordering:**
  - Packs are written first, then the index, then the snapshot. A snapshot only becomes visible once everything it references is durable.
  - A crash leaves at most unreferenced data, which `prune` collects.
- **Locking:** lock files in the repository. `backup` takes a shared lock and `prune` takes an exclusive one.
- **Versioning:** the repository config carries a format version.

The full specification is in [`docs/format.md`](../format.md).

## Consequences

- Incremental backups and deduplication across plans come for free.
- Every byte is authenticated, so `verify` checks something real.
- We own a non-trivial format. It needs a written spec and crash-consistency tests ([0018](0018-quality-and-observability.md)).
