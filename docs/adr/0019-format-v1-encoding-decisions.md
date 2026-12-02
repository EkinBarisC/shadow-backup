# 0019. Format v1 encodings: JSON trees, fixed pack size, compressed indexes

- Status: Accepted
- Date: 2026-12-02

## Context

`docs/format.md` §14 left three encoding questions open until the first backup and restore path existed (issue #12):

1. Should tree blobs use a binary encoding (MessagePack or custom) instead of deterministic JSON?
2. Should the default pack size adapt to the backend (larger for Azure Blob, smaller for removable media)?
3. Should snapshots and indexes be compressed with zstd before encryption?

Each answer is part of the on-disk format, so changing it later means a format version bump.

## Decision

1. **Trees stay deterministic JSON.** Nodes are sorted by name (ordinal), properties have a fixed order, absent properties are omitted, and there is no whitespace. Tree blobs go through the normal blob path, so they are zstd-compressed whenever that helps, which removes most of the size cost of JSON (repeated keys). One tree is a single directory, so parsing cost is spread across the walk and is small next to chunking and hashing. JSON stays readable in debugging and needs no extra dependency. Determinism is what dedup needs, and the encoder guarantees it.
2. **The pack size is fixed per repository, not adaptive.** `packTargetSize` is written to `config` at `init` (32 MiB by default) and every writer uses it. Readers never depend on it, because the index records offsets and lengths. A later backend can ship a different default at `init` without a format change. Adapting at run time would add a policy layer with no proven benefit yet.
3. **Index files are always zstd-compressed before encryption. Snapshots are not.** Indexes grow with the number of blobs (about 1 M entries per TB at 1 MiB chunks) and are read in full when a repository is opened, so halving them matters. The zstd frame records its own content size, and readers cap it (1 GiB) so a hostile frame cannot exhaust memory. Snapshots are a few hundred bytes, so compression would add a code path for no gain.

The pack header (§8) is a fixed-size binary record per blob, since it is only read when rebuilding an index and needs no flexibility.

## Consequences

- Large trees are larger and slower to parse than a binary encoding would be. If benchmarks show that tree handling dominates, a binary tree encoding needs a new format version.
- Repositories on slow removable media and on cloud storage use the same pack size unless `init` chooses differently.
- Reading an index always requires zstd, which the engine already needs for data blobs.
- The Argon2id calibration question from §14 was settled separately in format.md §4.2 (issue #13).
