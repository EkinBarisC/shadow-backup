# Roadmap

Each milestone can be demoed on its own. The engine is made solid before the UI is built ([ADR 0002](adr/0002-rewrite-from-scratch.md)).

## M1: Engine + CLI — done

Shipped December 2026. Repository format v1 is frozen and normative; a committed fixture repository guards it on every build.

- Repository format v1 ([format.md](format.md)): FastCDC chunker, HMAC Blob IDs, AES-256-GCM, Argon2id key files, zstd, packs, indexes, snapshots, locks.
- Local storage backend.
- CLI commands: `init`, `backup`, `snapshots`, `ls`, `restore`, `verify`, `forget`, `prune`, `key passwd`, `key recovery`.
- Tests: property-based round-trip tests and the crash-consistency suite with a fault-injecting backend.
- Benchmarks with BenchmarkDotNet.

## M2: Windows integration
- VSS interop library (`Vss.Net`, working name) with its own tests and NuGet package.
- Windows metadata: timestamps, attributes, ACLs, ADS, symlinks and junctions, cloud placeholders, EFS handling.
- SMB backend.
- `ShadowBackup.Service`:
  - Worker Service with gRPC over a named pipe, pipe ACLs and per-call authorization.
  - SQLite + EF Core state.
  - Scheduler: triggers, catch-up and conditions.
  - DPAPI key store.
- The CLI talks to the service.

## M3: WinUI app
- Setup wizard, Home, Plans, Repositories, Restore (timeline, flattened virtual tree, search, file history), Activity, Settings.
- Tray app, toasts, English and Turkish localization, accessibility pass.

## M4: Distribution, v1.0
- WiX v7 MSI (service, group, MajorUpgrade).
- CI/CD on GitHub Actions: x64 and ARM64, quality gates, tag-to-release.
- Update check and the elevated MSI upgrade flow.
- winget manifest, README with demo GIF and architecture diagram, threat model.

## After v1.0
- **M5:** Azure Blob backend.
- **M6:** USN Change Journal change source.
- **M7:** ProjFS, to browse snapshots as a read-only folder in Explorer.
- **M8:** SignPath Foundation code signing, then optional silent signed updates.
