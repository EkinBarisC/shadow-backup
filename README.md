# Shadow Backup

Encrypted, deduplicating, versioned backup for Windows. Think of it as Time Machine for a PC, built on .NET 10.

> **Status: being rewritten from scratch.** The design is complete and documented. Milestone M1 (engine and CLI, repository format v1) is done; M2 (Windows integration) is next. The original 2024 implementation is archived under the [`legacy`](../../tree/legacy) tag and branch.

## What it will do

- **Back up user folders** to an external disk, a NAS/SMB share, and later Azure Blob Storage.
- **Every snapshot is complete:** content-defined chunking and deduplication make every run cheap, and there are no fragile incremental chains.
- **Always encrypted:** AES-256-GCM with an Argon2id-protected key and a printable recovery key.
- **Consistent snapshots of open files** via Volume Shadow Copy.
- **Runs in the background:** as a Windows service, on a schedule, when a backup drive is plugged in, or after a missed run. A WinUI app and a CLI control it.
- **Restore** any file or folder from any point in time, with a timeline, search and per-file history.
- **Proven robust:** crash-consistency tests inject storage failures and power loss at random points.

## Architecture

```
 WinUI app (user) ─┐                       ┌─ VSS (in-house interop)
                   ├─ gRPC / named pipe ─▶ Service (LocalSystem) ─┼─ Engine (ShadowBackup.Core)
 CLI (user) ───────┘                       └─ SQLite state, scheduler, triggers
                                                    │
                                                    ▼
                                    Repository on disk / SMB / Azure Blob
                                    (packs, indexes, snapshots — all encrypted)
```

## Documentation

- [Domain language](CONTEXT.md)
- [Architecture decision records](docs/adr/README.md)
- [Repository format v1 (normative)](docs/format.md)
- [Roadmap](docs/roadmap.md)
- [Contributing: build, tests, commit messages, checks](CONTRIBUTING.md)

## License

MIT
