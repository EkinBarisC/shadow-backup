# Repository Format — Draft v1

> Status: **Draft**. It becomes normative when M1 ships. Until then, changes go through a PR that updates this file and its tests together.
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

- **Chunker:** FastCDC with the parameters from config. The 256-entry `ulong` gear table is generated deterministically from `GearSeed`, using HMAC-SHA256 in counter mode.
- **Blob ID:** `HMAC-SHA256(MacKey, plaintext)`, computed over the uncompressed content.
- **Blob plaintext before encryption:**
  - The content is zstd-compressed.
  - If compression does not shrink it, it is stored raw; the pack header records which.

## 8. Packs (`data/<xx>/<id>`)

```
blob_0 envelope | blob_1 envelope | ... | header envelope | header_length (uint32 LE)
```

- The header plaintext lists each blob in order: `type` (data or tree), `blobId` (32 B), `offset`, `storedLength`, `compressed` (bool), `rawLength`.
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

- The repository's index is the union of all index files, minus those listed in some file's `supersedes`.
- Index files are written after the packs they describe are durable.

## 10. Trees and nodes (tree blobs)

A tree blob uses **deterministic** UTF-8 JSON: nodes sorted by `name` with ordinal comparison, fixed property order, and no insignificant whitespace. Identical directories therefore produce identical Blob IDs and deduplicate.

```json
{ "nodes": [
  { "name": "report.docx", "type": "file",
    "size": 48213, "btime": "...", "mtime": "...", "ctime": "...", "atime": "...",
    "attributes": 32, "fileId": "0x0001000000001a2b",
    "content": ["<blob id>", ...],
    "streams": [ { "name": "Zone.Identifier", "content": ["<blob id>"] } ],
    "securityDescriptor": "<blob id>" },
  { "name": "src", "type": "dir", "subtree": "<tree blob id>", "...": "..." },
  { "name": "latest", "type": "symlink", "linkTarget": "v2\\build", "relative": true },
  { "name": "Old", "type": "junction", "linkTarget": "D:\\Archive" }
] }
```

- `fileId` is used only for change detection and is never restored.
- Security descriptors are stored as blobs (self-relative binary form), so identical ACLs deduplicate across files.

## 11. Snapshots (`snapshots/<id>`, encrypted, JSON)

```json
{
  "time": "2026-12-02T10:00:00Z",
  "tree": "<root tree blob id>",
  "parent": "<snapshot id>" | null,
  "host": "DESKTOP-1",
  "ownerSid": "S-1-5-21-...",
  "plan": { "id": "<uuid>", "name": "Documents" },
  "paths": ["C:\\Users\\me\\Documents"],
  "tags": [],
  "shadowCopy": true,
  "outcome": "succeeded" | "completedWithWarnings",
  "summary": { "files": 0, "dirs": 0, "bytesRead": 0, "bytesAdded": 0, "warnings": 0, "durationMs": 0 },
  "program": "ShadowBackup/1.0.0"
}
```

## 12. Locks (`locks/<id>`, encrypted, JSON)

```json
{ "exclusive": false, "host": "DESKTOP-1", "pid": 1234, "operation": "backup", "time": "...", "refreshed": "..." }
```

- The holder refreshes the lock every 5 minutes by writing a new lock and deleting the old one.
- A lock is **stale** if it has not been refreshed for 30 minutes. A stale lock is removed only if it was created by the same host with a dead PID, or after explicit user confirmation.
- Exclusive and shared locks are mutually exclusive. Any number of shared locks may coexist.

## 13. Operation protocols

### 13.1 Backup (shared lock)

1. Load the index and the parent snapshot.
2. Walk the sources inside one VSS snapshot set. For each file:
   - If size, mtime, ctime and fileId match the parent, reuse the parent's `content`.
   - Otherwise, chunk the file, compute Blob IDs, and queue only the blobs not already in the index.
3. Fill packs, then upload each pack when full.
4. After the packs are durable, write an index file for them.
5. Write tree blobs bottom-up, using the same pack and index flow.
6. Write the snapshot file. **The snapshot only becomes visible at this point.**
7. Release the lock.

If the run is interrupted, the uploaded packs and indexes stay. The next run finds those blobs in the index and does not upload them again (resume).

### 13.2 Forget (shared lock)

Delete the snapshot files that the retention policy no longer keeps. No data is removed.

### 13.3 Prune (exclusive lock)

1. **Mark:** collect every blob reachable from the remaining snapshots.
2. **Plan:** classify each pack as fully used, unused, or partly used. Partly used packs are repacked only if their unused share is above a threshold (default 10%).
3. **Repack:** write the still-used blobs from partly used packs into new packs.
4. **Reindex:** write new index files covering all live packs, with `supersedes` listing every old index file.
5. **Delete:** delete the old index files, then the unused and repacked packs.

A crash before step 5 leaves extra, unreferenced data. A crash during step 5 leaves orphaned packs that no index references. Both are valid states, and the next prune cleans them up.

### 13.4 Verify

- **Structural:** check that the index and the pack listing agree, that every blob referenced by a snapshot is indexed, and that every pack file's name matches the SHA-256 of its contents.
- **Data:** decrypt and authenticate blobs, then recompute their Blob IDs. Runs on all blobs or a random sample (`--read-data-subset`).

## 14. Open questions (resolve before M1 is final)

- Should tree blobs use a binary encoding (MessagePack or a custom one) instead of deterministic JSON, for speed and size on large trees?
- Should the default pack size be adaptive per backend: larger for Azure Blob, smaller for removable media?
- Should snapshots and indexes be compressed with zstd before encryption, which matters for large indexes?
- ~~How should Argon2id parameters be calibrated on low-end hardware without dropping below the security floor?~~ Resolved in §4.2: only `t` is raised (3 to 12) on fast machines; slow machines keep the floor and accept a longer unlock.
