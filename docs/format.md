# Repository Format v1

> Status: **Normative**, frozen when M1 shipped. This file is the definition of format version 1: an implementation that writes what it describes, and reads what it describes, is compatible. The words *must*, *never* and *rejects* are requirements.
> Freeze: repositories written by any v1 build open, list, verify and restore with every later build. Committed fixture repositories hold that promise, checked on every build: `tests/ShadowBackup.Core.Tests/Fixtures/repository-v1` (`FormatFixtureTests`, written by M1) and `Fixtures/repository-v1-metadata` (`MetadataFormatFixtureTests`, with the descriptive properties M2 added under §15); when a test against it fails, the change is wrong, not the fixture. Changing what v1 writers produce or v1 readers accept needs a new `formatVersion` (§15).
> Background and rationale: [ADR 0004](adr/0004-content-addressed-storage-engine.md), [ADR 0005](adr/0005-encryption-and-key-management.md), [ADR 0006](adr/0006-compression-zstd.md). Vocabulary: [CONTEXT.md](../CONTEXT.md).

## 1. Goals and invariants

1. **Confidentiality and integrity:** everything except the repository marker and key files is encrypted and authenticated.
2. **Crash safety:** at every point during any operation, the repository is valid. A crash leaves at most unreferenced data, which prune removes later.
3. **Independent snapshots:** a snapshot never depends on another snapshot to restore.
4. **Immutability:** files are written once and never modified in place. Changes happen by writing new files and then deleting old ones.
5. **Backend-agnostic:** the only operations required are put-if-absent, get, range-get, list and delete.

## 2. Layout

```
<repository root>/
  shadow-backup.repo        plaintext marker (JSON)
  config                    encrypted repository config
  keys/<id>                 plaintext key files (wrapped master key)
  snapshots/<id>            encrypted snapshot objects
  index/<id>                encrypted index files
  data/<xx>/<id>            packs; <xx> = first two hex chars of <id>
  locks/<id>                encrypted lock files
```

- `<id>` is the lowercase hex SHA-256 of the file's stored bytes (ciphertext). Anyone, even without the key, can therefore detect storage-level corruption.
- Writers use put-if-absent. A name collision with different content is a fatal error.

## 3. Repository marker (`shadow-backup.repo`, plaintext)

```json
{ "magic": "shadow-backup", "formatVersion": 1, "repositoryId": "<uuid>" }
```

A reader refuses a `formatVersion` it does not support.

`init` writes the key file and the config first and the marker last, so an interrupted `init` never leaves something that looks like a repository. `init` refuses a destination that already holds a marker or any other object.

## 4. Keys

### 4.1 Key hierarchy

- `MasterSecret`: 32 random bytes, generated at `init`.
- The following subkeys are derived with HKDF-SHA256 (BCL `HKDF`), using `MasterSecret` as the IKM, `repositoryId` as the salt (the UTF-8 bytes of its lowercase hyphenated text, exactly as written in the marker), and the UTF-8 label below as `info`:

| Subkey | `info` label | Use |
|---|---|---|
| `EncKey` (32 B) | `"sb/v1/enc"` | AES-256-GCM for every encrypted object |
| `MacKey` (32 B) | `"sb/v1/blob-id"` | HMAC-SHA256 Blob IDs |
| `GearSeed` (32 B) | `"sb/v1/gear"` | Seed for the FastCDC gear table |

### 4.2 Key file (`keys/<id>`, plaintext JSON)

```json
{
  "kind": "password" | "recovery",
  "created": "2026-12-02T10:00:00Z",
  "kdf": { "alg": "argon2id", "m": 262144, "t": 3, "p": 1, "salt": "<base64 16B>" },
  "wrapped": "<base64 nonce(12) | AES-256-GCM(KEK, MasterSecret) | tag(16)>"
}
```

- `KEK` = Argon2id(secret, salt, m, t, p), with a 32-byte output. `m` is in KiB and `p` must be 1. The parameters shown are the defaults, which are also the security floor.
- **Calibration:** whenever a key file is written (`init`, password change, recovery-key rotation), the writer times one derivation at the floor (once per process) and raises `t` so that unlocking takes about 0.5 s: `t = clamp(floor(3 × 0.5 s / measured), 3, 12)`. `m` stays at 262144, so a key file written on a large machine still opens on a small one, and the cap of 12 keeps a key file written on a fast machine usable on a slower one. On a machine where the floor already takes longer than 0.5 s, the floor is written as-is: unlocking is slower there, but never weaker. Readers use whatever parameters the key file holds.
- A password `secret` is the UTF-8 encoding of the password after Unicode NFC normalization, so the same password typed on any system opens the repository.
- `wrapped` uses the envelope of §5 with `KEK` as the key and empty associated data.
- A reader rejects a key file whose `alg` is not `argon2id`, whose salt is not 16 bytes, or whose parameters are out of bounds (`p` ≠ 1, `m` above 4 GiB, `t` above 64), so a hostile key file cannot exhaust memory or time.
- `init` writes two key files, one `password` and one `recovery`, before the config and the marker. A reader tries only the key files whose `kind` matches the credential.

### 4.3 Recovery key and key-file replacement

- The **recovery key** is 32 random bytes. Its key-file `secret` is those 32 raw bytes; its key file uses the same KDF with `kind: "recovery"`.
- **Display form:** the 32 bytes followed by a 3-byte checksum (the first 3 bytes of SHA-256 of the 32 bytes) make 35 bytes = 56 RFC 4648 base32 characters (`A–Z`, `2–7`, no padding), shown as 8 groups of 7 joined by `-`, for example `ABCDEFG-HIJKLMN-OPQRSTU-VWXYZ23-4567ABC-DEFGHIJ-KLMNOPQ-RSTUVWX`.
- **Parsing:** case, spaces and `-` are ignored, and `0`, `1`, `8` are read as `O`, `I`, `B`. Anything other than 56 base32 characters, or a checksum mismatch, is rejected as mistyped before any key derivation runs.
- **Replacement** (password change, recovery-key rotation): write the new key file of that `kind` first, then delete every other key file of the same `kind`. An interruption in between leaves both the old and the new credential working, never neither; repeating the operation removes the leftover. Key files of the other `kind`, the config, and all data are untouched; nothing is re-encrypted.

## 5. Encrypted object envelope

Every encrypted file and every blob inside a pack uses:

```
nonce (12 B, random) | ciphertext | tag (16 B)
```

- AES-256-GCM with `EncKey`.
- Associated data: the object type byte (`0x01` config, `0x02` snapshot, `0x03` index, `0x04` lock, `0x10` data blob, `0x11` tree blob, `0x20` pack header). This prevents swapping an object of one type in for another.
- Nonce budget: random 96-bit nonces stay safe for well over 2³² encryptions under one key. At about 1 MiB per blob, that is petabytes. Key rotation is out of scope for v1.

## 6. Config (`config`, encrypted, JSON)

```json
{
  "formatVersion": 1,
  "chunker": { "alg": "fastcdc", "min": 262144, "avg": 1048576, "max": 8388608 },
  "packTargetSize": 33554432,
  "compression": { "alg": "zstd", "level": 3 }
}
```

## 7. Blobs and chunking

- **Chunker:** FastCDC with normalized chunking and the parameters from config (`avg` must be a power of two).
  - **Gear table:** 256 `ulong` entries. For each counter `i` = 0..63, `HMAC-SHA256(GearSeed, uint32 LE i)` yields 32 bytes, read as four little-endian `ulong`s that become entries `4i`..`4i+3`.
  - **Rolling hash:** `h = (h << 1) + gear[byte]` (wrapping, starting at 0 for each chunk). Hashing starts at offset `min`; a cut is placed after byte `i` when `h & mask == 0`.
  - **Masks:** with `b = log2(avg)`, the mask is the top `b + 2` bits of `h` for offsets below `avg` and the top `b - 2` bits from `avg` on. The top bits depend on the last 64 bytes only.
  - A chunk is never longer than `max`; the last chunk of a file may be shorter than `min`. An empty file has no chunks.
- **Blob ID:** `HMAC-SHA256(MacKey, plaintext)`, computed over the uncompressed content.
- **Blob plaintext before encryption:**
  - The content is zstd-compressed.
  - If compression does not shrink it, it is stored raw; the pack header records which.

## 8. Packs (`data/<xx>/<id>`)

```
blob_0 envelope | blob_1 envelope | ... | header envelope | header_length (uint32 LE)
```

- The header plaintext is a sequence of fixed 50-byte entries, one per blob, in order: `type` (u8: 0 data, 1 tree) | `compressed` (u8: 0 or 1) | `blobId` (32 B) | `offset` (u64 LE) | `storedLength` (u32 LE) | `rawLength` (u32 LE). The entry count is the header length divided by 50.
- A pack is uploaded once its blobs reach `packTargetSize` (the last pack of a run may be smaller). The pack size is fixed per repository in its config; see [ADR 0019](adr/0019-format-v1-encoding-decisions.md).
- A pack holds blobs of a single type. Data packs and tree packs are kept apart so that prune and cache behaviour stay simple.
- A pack is complete only when uploaded in full; partial uploads are never visible, because put-if-absent is atomic.

## 9. Index (`index/<id>`, encrypted, JSON)

```json
{
  "supersedes": ["<index id>", ...],
  "packs": [
    { "id": "<pack id>", "blobs": [ { "id": "<blob id>", "type": "data", "offset": 0, "length": 1048604, "compressed": true, "rawLength": 1310720 } ] }
  ]
}
```

- The JSON is zstd-compressed before encryption (always; the frame records its content size). See [ADR 0019](adr/0019-format-v1-encoding-decisions.md).
- `length` is the stored length of the blob envelope in the pack; `rawLength` is the length of the uncompressed plaintext.
- The repository's index is the union of all index files, minus those listed in some file's `supersedes`.
- Index files are written after the packs they describe are durable. A backup writes an index file for every 8 data or tree packs it uploaded, after the last of them, and one for the remaining packs at the end (§13.1, resume).

## 10. Trees and nodes (tree blobs)

A tree blob uses **deterministic** UTF-8 JSON: nodes sorted by `name` with ordinal comparison, fixed property order (as in the example), absent properties omitted, and no insignificant whitespace. Identical directories therefore produce identical Blob IDs and deduplicate. Like data blobs, tree blobs are zstd-compressed when that helps.

```json
{ "nodes": [
  { "name": "Old", "type": "junction", "btime": "...", "mtime": "...", "attributes": 1040, "linkTarget": "D:\\Archive" },
  { "name": "latest", "type": "symlink", "btime": "...", "mtime": "...", "attributes": 1056, "linkTarget": "v2\\build", "relative": true },
  { "name": "report.docx", "type": "file",
    "size": 48213, "btime": "2026-01-15T09:00:00+00:00", "mtime": "2026-01-15T09:30:12.1234567+00:00", "ctime": "...",
    "attributes": 32, "fileId": "0x0001000000001a2b", "securityDescriptor": "<blob id>",
    "streams": [ { "name": "Zone.Identifier", "content": ["<blob id>"] } ],
    "content": ["<blob id>", ...] },
  { "name": "src", "type": "dir", "btime": "...", "mtime": "...", "attributes": 16, "securityDescriptor": "<blob id>", "subtree": "<tree blob id>" }
] }
```

The properties of each node type, in the order they are written; a v1 writer writes exactly these, omitting only the ones marked optional:

| `type` | Properties |
|---|---|
| `file` | `name`, `type`, `size`, `btime`, `mtime`, `ctime`?, `attributes`, `fileId`?, `securityDescriptor`?, `streams`?, `content` |
| `dir` | `name`, `type`, `btime`, `mtime`, `attributes`, `securityDescriptor`?, `streams`?, `subtree` |
| `symlink` | `name`, `type`, `btime`, `mtime`, `attributes`, `linkTarget`, `relative`? |
| `junction` | `name`, `type`, `btime`, `mtime`, `attributes`, `linkTarget` |

`?` = optional: `ctime` and `fileId` are absent where the platform does not provide them (non-Windows); `securityDescriptor` is absent where none was read; `streams` is present only when the entry has named streams (never as `[]`); `relative` is present only as `true`. An empty file has `"size": 0` and `"content": []`. Readers reject a `file` without `content`, a `dir` without `subtree`, and a link without `linkTarget`. A node of any other `type` is not v1 data (§15); a reader that meets one reports it by path and never skips it silently: restore fails that entry and restores the rest, `ls` and verify report it, and prune stops without deleting anything, because it cannot tell which blobs such a node uses.

- Timestamps are UTC, written as `yyyy-MM-ddTHH:mm:ss[.fffffff]+00:00`: up to seven fractional digits (100 ns, the NTFS resolution) with trailing zeros dropped, and no fraction at all when it is zero. This is the round-trip form of System.Text.Json; the same rule applies to every timestamp in this document. `attributes` is the numeric Windows file-attribute mask.
- A `name` is one path segment: never empty, `.` or `..`, and without `/`, `\`, `:` or NUL. Readers reject other names.
- The snapshot's root tree holds one node per backup source, named after the source's last path segment (a drive root after its letter).
- `fileId` is used only for change detection and is never restored. It is the 64-bit NTFS file index (`GetFileInformationByHandle`) as `0x` plus 16 lowercase hex digits. `ctime` is the NTFS change time (`FILE_BASIC_INFO.ChangeTime`), which moves on any content or metadata change even when `mtime` is set back.
- File metadata (`btime`, `mtime`, `ctime`, `attributes`, `fileId`) is taken before the content is read, so a file that changes while it is read looks changed to the next run.
- `atime` is not stored: reading a file for backup can change it, which would defeat tree deduplication.
- `symlink` and `junction` nodes record the link itself and are never followed: `linkTarget` is the target exactly as stored in the link (a junction's print name, e.g. `D:\Archive`), plus `btime`, `mtime` and `attributes` of the link; they have no `size`, `content` or `subtree`. `relative` is `true` for a symlink whose target is not fully qualified and omitted otherwise. Whether a symlink is a file or a directory symlink is the `0x10` (directory) bit of its `attributes`. Readers reject link nodes without a `linkTarget`. Other reparse points (for example cloud placeholders) are skipped with a warning.
- Restore re-applies `btime`, `mtime` and the settable attribute bits (read-only, hidden, system, archive, temporary, offline, not-content-indexed); the others follow from how the entry is created. A folder gets its timestamps after its contents are restored. Links are recreated as links of the same kind with the same target, which is neither checked nor followed. A symlink that cannot be created (no create-symlink privilege or Developer Mode) is reported as a warning and the restore completes with warnings. When restoring into a folder with a conflict policy, a folder that already existed keeps its own metadata, and an existing entry is never replaced by a link (keep-both restores the link under a free name).
- `securityDescriptor` and `streams` were added within v1 by M2 ([ADR 0014](adr/0014-windows-metadata-fidelity.md)), under the rule for descriptive properties in §15: the M1 reader does not know them, and still restores the entry's contents, timestamps and attributes with one warning per entry, and its prune keeps the blobs they reference.
  - `securityDescriptor` is the Blob ID of a **data blob** holding the entry's security descriptor in self-relative binary form, with owner, group and DACL and never the SACL (`GetSecurityInfo` with `OWNER`, `GROUP` and `DACL_SECURITY_INFORMATION`). Equal ACLs give equal bytes and so one blob, however many entries share them. It is read on every backup, also for files reused unchanged from the Parent snapshot (a changed ACL also moves `ctime`). Restore applies it only when asked (owner, group and DACL exactly as stored, using `SeRestorePrivilege` where held, so other owners can be set); a descriptor that cannot be applied is a warning for that entry.
  - `streams` lists the entry's named `$DATA` streams (alternate data streams such as `Zone.Identifier`) in ordinal order of `name`: `name` is the stream name without the leading colon or the `:$DATA` type, never empty and without `/`, `\`, `:` or NUL; `content` is the stream's chunk list, exactly like a file's `content`. Readers reject a stream without a valid `name` or without `content`.
  - Prune keeps, and verify checks, the blobs these properties reference like `content`.

## 11. Snapshots (`snapshots/<id>`, encrypted, JSON)

```json
{
  "time": "2026-12-02T10:00:00Z",
  "tree": "<root tree blob id>",
  "parent": "<snapshot id>" | null,
  "host": "DESKTOP-1",
  "paths": ["C:\\Users\\me\\Documents"],
  "tags": [],
  "outcome": "succeeded" | "completedWithWarnings",
  "summary": { "files": 0, "dirs": 0, "bytesRead": 0, "bytesAdded": 0, "warnings": 0, "durationMs": 0 },
  "program": "ShadowBackup/1.0.0",
  "plan": { "id": "<uuid>", "name": "Documents" }
}
```

- Snapshots are encrypted JSON without compression; they are small.
- `time` is when the run started. `paths` are the full paths of the sources, in the order given; `tags` are case-sensitive labels. `summary.files`/`dirs` count what the snapshot holds, `bytesRead` what the run read from the sources, `durationMs` the run's wall time.
- `bytesAdded` counts the stored bytes of the packs and index files the run wrote; a backup of unchanged content adds 0.
- `parent` is the Parent snapshot the run compared against (§13.1), or `null` for the first backup of the plan or sources. It is informational: restore never needs it.
- `plan` is omitted for a manual backup; readers treat a missing `plan` as none. The implementation writes it after `program`: property order in snapshots carries no meaning (unlike trees, they are never deduplicated).
- `ownerSid` and `shadowCopy` were added within v1 by M2 (§15). `ownerSid` is the SID (string form, `S-1-5-21-…`) of the account that owns the snapshot; it is absent for an unowned snapshot (made by the offline CLI or before M2). `shadowCopy` is `true` when every source was read from a VSS shadow copy and is omitted otherwise. Both are written after `plan`:

```json
{ "time": "...", "tree": "...", ..., "program": "ShadowBackup/1.0.0", "plan": { "id": "<uuid>", "name": "Documents" },
  "ownerSid": "S-1-5-21-1000000001-2000000002-3000000003-1001", "shadowCopy": true }
```

## 12. Locks (`locks/<id>`, encrypted, JSON)

```json
{ "exclusive": false, "host": "DESKTOP-1", "pid": 1234, "operation": "backup", "time": "...", "refreshed": "..." }
```

- The holder refreshes the lock every 5 minutes by writing a new lock and deleting the old one. `time` stays the time the lock was first taken; `refreshed` is the time of the latest write. Both are UTC.
- A lock is **stale** if its `refreshed` time is more than 30 minutes before the reader's clock. A stale lock is removed only if it was created by the same host (machine name, compared case-insensitively) with a dead PID, or after explicit user confirmation (`locks --remove`). A lock that is not stale is removed only when the user forces it.
- Exclusive and shared locks are mutually exclusive. Any number of shared locks may coexist. Backup, restore and forget take a shared lock; prune takes an exclusive one. Verify writes no lock but waits for an exclusive one (§13.4).
- Acquiring, since the backend has no compare-and-swap: list the locks and stop if a conflicting one is held (after removing conflicting locks that are stale with a dead same-host PID); write the new lock; list again, and if a conflicting lock is now present, delete the new lock and treat the repository as locked. Two racing acquirers may both back off, but never both proceed. A caller may poll and retry until a wait timeout instead of failing at once.
- Releasing deletes the lock. A process that crashes leaves its lock, which turns stale after 30 minutes.

## 13. Operation protocols

### 13.1 Backup (shared lock)

1. Load the index and the parent snapshot. The parent is the latest snapshot (by `time`) of the same `plan` (by `id`). For a manual backup (no plan) it is the latest snapshot with the same `host` and the same `paths` in the same order, compared case-insensitively.
2. Walk the sources (from M2, inside one VSS snapshot set; M1 reads the live files). For each file:
   - If size, mtime, ctime and fileId match the node at the same path in the parent (both present), and every blob of its `content` is in the index, reuse the parent's `content` without reading the file. "Force reread" skips this step. Its `streams` are reused the same way (a stream change moves ctime), but only from a parent node that recorded them: a node with neither `streams` nor `securityDescriptor` was written before streams were stored, so the file's streams are read (not assumed absent), and so are streams with a blob missing from the index.
   - Otherwise, chunk the file, compute Blob IDs, and queue only the blobs not already in the index.
   - A file that cannot be read is left out of the snapshot and recorded as a warning; the run's outcome becomes `completedWithWarnings`.
3. Fill packs, then upload each pack when full.
4. After the packs are durable, write an index file for them.
5. Write tree blobs bottom-up, using the same pack and index flow.
6. Write the snapshot file. **The snapshot only becomes visible at this point.**
7. Release the lock.

Steps 2–5 may overlap. The implementation runs them as a pipeline over bounded queues (scan → read → chunk → hash → compress+encrypt → pack → upload), stores a folder's tree as soon as its children have IDs, and uploads several packs at once. Which pack a blob lands in, and the order in which packs are uploaded, are therefore not deterministic; readers must not rely on either. The ordering rules that matter still hold: an index file is written only after every pack it lists is durable, and the snapshot only after that index.

Cancellation is honoured up to step 6; the snapshot write itself is never interrupted. A cancelled run therefore leaves no snapshot, only packs and possibly an index that the next run or prune deals with.

If the run is interrupted, the uploaded packs and indexes stay. The next run finds those blobs in the index and does not upload them again (resume).

To make that possible, a backup writes an index file after every 8 uploaded packs (each listing only packs already durable) and one more for the rest at the end; a run therefore leaves several index files. An interrupted run loses at most the packs uploaded since its last index file: those stay unreferenced until prune deletes them, and the next run uploads their blobs again. Indexed blobs that no snapshot references are reused by the next run, or removed by prune as unused.

### 13.2 Forget (shared lock)

Delete the snapshot files that the retention policy no longer keeps. No data is removed.

1. Take a shared lock, then read every snapshot (optionally narrowed by a path, tag or plan filter).
2. Group the snapshots: by `plan.id` when present, otherwise by `host` plus the set of `paths` (both compared case-insensitively). Groups are evaluated independently, so unrelated data sets never thin each other out.
3. In each group, walk the snapshots newest first (ties by ID). `keep-last N` keeps the first N. Each period rule (`hourly`, `daily`, `weekly` = ISO week starting Monday, `monthly`, `yearly`) keeps the first snapshot it sees in each new period until it has kept N periods; periods without snapshots do not count. Periods are computed in the local time zone of the machine running forget. A count may be unlimited. A snapshot is kept if any rule keeps it; a policy whose counts are all 0 is refused.
4. Delete the snapshot files of the snapshots no rule keeps. A dry run stops after step 3, without taking the lock.

Defaults: keep-last 0, hourly 24, daily 30, weekly 12, monthly 60, yearly unlimited (ADR 0015). A kept snapshot whose `parent` was forgotten keeps its dangling `parent`; it is only a hint for change detection.

### 13.3 Prune (exclusive lock)

1. **Mark:** collect every blob reachable from the remaining snapshots.
2. **Plan:** classify each pack as fully used, unused, or partly used. Partly used packs are repacked only if their unused share is above a threshold (default 10%).
3. **Repack:** write the still-used blobs from partly used packs into new packs.
4. **Reindex:** write new index files covering all live packs, with `supersedes` listing every old index file.
5. **Delete:** delete the old index files, then the unused and repacked packs.

A crash before step 5 leaves extra, unreferenced data. A crash during step 5 leaves orphaned packs that no index references. Both are valid states, and the next prune cleans them up.

Details:
- **Mark** reads every remaining snapshot file and walks its trees from the root; a blob is used if a tree reaches it (`subtree`, `content`). Prune computes the kept snapshots from the snapshot files present, never by re-running retention. A snapshot, tree or used blob that cannot be read, or a used blob that no existing pack holds, aborts the prune before it writes anything.
- **Plan:** each used blob is kept in exactly one existing pack (where the index finds it, else another copy). A pack is *unused* when it keeps no blob, *fully used* when every blob it holds is kept there, and *partly used* otherwise; its unused share is the stored bytes of its other blobs (unused ones and duplicates) divided by the stored bytes of all its blobs. A partly used pack is repacked when that share is above the waste threshold (default 10%, from 0 = any waste to 1 = never), otherwise it is kept as it is. Packs that no index lists (left by an interrupted run or prune) are deleted. Objects under `data/` whose name is not a pack name are left alone.
- **Repack** copies the stored blob envelopes unchanged (they do not depend on their position), after authenticating each one, into new packs, one blob type per pack, filled to `packTargetSize` like a backup fills them.
- **Reindex** writes a single index file: every kept pack with all of its entries, plus the new packs, with `supersedes` listing every index file present at the start. A single file means the old ones are superseded all at once or not at all.
- **Delete** removes every index file present at the start, then the unused, repacked and unreferenced packs.
- If nothing is unused, repackable, unreferenced or superseded, prune writes and deletes nothing.
- A dry run stops after planning, without taking the lock, and reports the space that would be freed (stored bytes of deleted and repacked packs minus the new packs; unreferenced packs are counted, not sized) and rewritten (stored bytes copied).

### 13.4 Verify

- **Structural:** check that the index and the pack listing agree, that every blob referenced by a snapshot is indexed, and that every pack file's name matches the SHA-256 of its contents.
  - Every content-addressed file (key files, indexes, snapshots, packs) is hashed against its name, so a flipped byte anywhere is found even where authentication alone would not see it (key files are plaintext).
  - Each indexed pack's header is decrypted and compared with its index entries. A pack whose hash does not match has all of its blobs authenticated, to find which ones are damaged.
  - Every snapshot's trees are read (and so authenticated) to find the blobs it references.
  - Packs that no index lists are counted, not reported as problems: they are the valid leftovers of an interrupted run (§13.1, §13.3).
- **Data:** decrypt and authenticate blobs, then recompute their Blob IDs. Runs on all blobs or a random sample (`--read-data-subset`); the sample is a random share of the packs, each read in full.
- Verify takes no lock, so it never blocks backups and needs no write access. It must not mistake a running prune for damage, so it does not start while a lock that is exclusive and not stale is held (waiting like an acquirer would), and afterwards it lists `index/` again: if an index file it saw at the start is gone, a prune ran meanwhile, and instead of reporting problems (or a missing object) it fails as locked and asks to be run again.
- Verify is strictly read-only (list, get and range-get only) and does not stop at the first problem. Each problem names the damaged object and the snapshots and files that depend on it.
- Opening a repository tolerates a damaged key file of either kind as long as the credential's own key file unwraps; if none unwraps and a key file of that kind is damaged (malformed, or its contents do not match its name), the open fails as corrupt rather than as a wrong credential.

## 14. Resolved questions

All questions raised while v1 was a draft were settled before the freeze:

- ~~Should tree blobs use a binary encoding (MessagePack or a custom one) instead of deterministic JSON, for speed and size on large trees?~~ No: deterministic JSON, zstd-compressed as a blob ([ADR 0019](adr/0019-format-v1-encoding-decisions.md)).
- ~~Should the default pack size be adaptive per backend: larger for Azure Blob, smaller for removable media?~~ No: fixed per repository in `config`, 32 MiB by default ([ADR 0019](adr/0019-format-v1-encoding-decisions.md)).
- ~~Should snapshots and indexes be compressed with zstd before encryption, which matters for large indexes?~~ Indexes yes, always; snapshots no ([ADR 0019](adr/0019-format-v1-encoding-decisions.md)).
- ~~How should Argon2id parameters be calibrated on low-end hardware without dropping below the security floor?~~ Resolved in §4.2: only `t` is raised (3 to 12) on fast machines; slow machines keep the floor and accept a longer unlock.
- Should access time (`atime`) be stored? No: reading a file for backup can change it, which would defeat tree deduplication (§10, [ADR 0019](adr/0019-format-v1-encoding-decisions.md)).

## 15. Compatibility and change rules

- **JSON documents** (marker, key files, config, index files, snapshots, trees, locks) are UTF-8 JSON with camelCase property names. Readers require the properties this document lists as present and ignore properties they do not know, with the restore warning and prune rule below for tree nodes; writers of v1 write only the properties defined here (and the descriptive properties added to it under the rule below). Tree blobs additionally follow the deterministic encoding of §10, because their bytes are hashed into Blob IDs.
- **Binary structures** (envelope §5, pack layout and header entries §8, chunker and gear table §7) have no extension points.
- **Descriptive properties stay in v1.** A new *optional* property on a tree node or a snapshot that only describes the entry or the run further is added within v1, through a PR that updates this file and its tests together, and adds or extends a committed fixture that holds it. M2 added `securityDescriptor` and `streams` on nodes (§10) and `ownerSid` and `shadowCopy` on snapshots (§11) this way; an M1 reader sees a node such as

  ```json
  { "name": "a.txt", "type": "file", ..., "fileId": "0x…", "securityDescriptor": "<blob id>", "streams": [ { "name": "Zone.Identifier", "content": ["<blob id>"] } ], "content": [...] }
  ```

  restores `a.txt`'s contents, timestamps and attributes, warns once that it cannot restore its `securityDescriptor, streams` metadata, and its prune keeps both referenced blobs. Its absence must keep today's meaning, and ignoring it must lose no file contents. Readers that do not know such a property:
  - ignore it everywhere else, so `snapshots`, `ls`, verify, forget and prune work on such snapshots unchanged. Prune copies blobs verbatim and never re-encodes a tree, so the property survives;
  - keep the blobs it may use: a descriptive property references blobs only as Blob ID strings (64 lowercase hex characters, anywhere in its value, as `securityDescriptor` and `streams[].content` do). Prune treats every such string in a node's unknown properties as used if the index holds that blob, and walks it if it is a tree blob; a string that merely looks like a Blob ID only keeps a blob longer. Verify does not check these references;
  - **warn on restore**: each restored entry whose node has unknown properties gets one warning naming its path and those properties, saying this version cannot restore that metadata. Contents, timestamps and attributes are still restored, and the restore completes with warnings, not succeeded. Unknown snapshot properties are not warned about: nothing is restored from them;
  - never carry it forward: when change detection reuses a Parent's file node, the new snapshot records only what this version captured itself (the reused content plus freshly read metadata), so the unknown property is absent from it. A later backup by a version that knows the property records it again.
- **Everything else requires `formatVersion` 2**: any change to how existing data must be read, namely the envelope, key derivation, chunking, Blob IDs, tree encoding, pack layout or index layout, a new meaning for an existing property, a new required property, or a new node `type`. That means a v1 reader refuses the repository (§3) instead of misreading it, a reader that still opens v1 repositories, and a new fixture next to the v1 one. The v1 fixture is never regenerated. A v1 reader that nevertheless meets an unknown node `type` treats it as in §10: reported by path, never skipped silently, and prune refuses to run.
- **Not format:** pipeline order, parallelism, which pack a blob lands in, how many index files a run writes, and when locks are refreshed may change freely within the rules of §12 and §13.
