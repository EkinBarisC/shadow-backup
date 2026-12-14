# Roadmap

Each milestone can be demoed on its own. The engine is made solid before the UI is built ([ADR 0002](adr/0002-rewrite-from-scratch.md)).

## M1: Engine + CLI — done

Shipped December 2026. Repository format v1 is frozen and normative; a committed fixture repository guards it on every build.

- Repository format v1 ([format.md](format.md)): FastCDC chunker, HMAC Blob IDs, AES-256-GCM, Argon2id key files, zstd, packs, indexes, snapshots, locks.
- Local storage backend.
- CLI commands: `init`, `backup`, `snapshots`, `ls`, `restore`, `verify`, `forget`, `prune`, `key passwd`, `key recovery`.
- Tests: property-based round-trip tests and the crash-consistency suite with a fault-injecting backend.
- Benchmarks with BenchmarkDotNet.

## M2: Windows integration — done

Shipped December 2026. The repository format stays v1: the new descriptive properties were added under the forward-compatibility rule ([format.md](format.md) §15), guarded by a second committed fixture repository.

- VSS interop library (`Vss.Net`) with its own tests and NuGet package; every run reads its sources from one shadow copy set, falling back to live files with a warning.
- Windows metadata ([ADR 0014](adr/0014-windows-metadata-fidelity.md)): security descriptors, alternate data streams, cloud placeholders (skipped unless hydrated or opted in), EFS files (skipped with a warning).
- SMB backend, with stored share credentials and transient-error retries.
- `ShadowBackup.Service`:
  - Worker Service with gRPC over a named pipe, pipe ACLs and per-call authorization; owner checks at run time through S4U ([ADR 0008](adr/0008-security-model.md)).
  - SQLite + EF Core state: repositories, plans, trigger state, maintenance schedules and run history.
  - Scheduler: interval, daily, weekly and drive-connect triggers, catch-up, conditions, coalescing and background priority.
  - Retention after each plan backup, and maintenance runs (prune and verify) per repository.
  - DPAPI key store.
- The CLI talks to the service (`repo`, `plan`, `runs`, `service status`), and keeps an offline mode for disaster recovery.

## M3: WinUI app — done

Shipped December 2026.

- Setup wizard, Home, Plans, Repositories, Restore (timeline, flattened virtual tree, search, file history), Activity, Settings.
- Tray app, toasts, English and Turkish localization, accessibility pass.

## M4: Distribution, v1.0 — done

Shipped December 2026 as v1.0.0.
- WiX v7 MSI (service, group, MajorUpgrade).
- CI/CD on GitHub Actions: x64 and ARM64, quality gates, tag-to-release.
- Update check and the elevated MSI upgrade flow.
- winget manifest, README with demo GIF and architecture diagram, threat model.

## After v1.0
- **M5:** Azure Blob backend.
- **M6:** USN Change Journal change source.
- **M7:** ProjFS, to browse snapshots as a read-only folder in Explorer.
- **M8:** SignPath Foundation code signing, then optional silent signed updates.
