# Architecture Decision Records

| # | Decision |
|---|---|
| [0001](0001-record-architecture-decisions.md) | Record architecture decisions |
| [0002](0002-rewrite-from-scratch.md) | Rewrite from scratch; archive the legacy implementation |
| [0003](0003-product-scope.md) | Product scope: personal backup for a single Windows PC |
| [0004](0004-content-addressed-storage-engine.md) | Own content-addressed, deduplicating storage engine |
| [0005](0005-encryption-and-key-management.md) | Mandatory encryption and key management |
| [0006](0006-compression-zstd.md) | Compression with zstd behind an abstraction |
| [0007](0007-process-architecture.md) | Windows Service + gRPC over named pipes + GUI + CLI |
| [0008](0008-security-model.md) | Security model: no privilege-escalation oracle |
| [0009](0009-platform-and-solution-layout.md) | Platform (.NET 10 LTS) and solution layout |
| [0010](0010-vss-interop-library.md) | In-house VSS interop as a standalone library |
| [0011](0011-ui-winui.md) | GUI with WinUI (Windows App SDK 2.x) |
| [0012](0012-local-state-sqlite-efcore.md) | Service state in SQLite via EF Core |
| [0013](0013-change-detection.md) | Change detection via parent snapshot; USN journal later |
| [0014](0014-windows-metadata-fidelity.md) | Windows file metadata and special files |
| [0015](0015-scheduling-retention-prune.md) | Scheduling, triggers, retention and prune |
| [0016](0016-storage-backends.md) | Storage backends |
| [0017](0017-distribution-licensing-updates.md) | Distribution, licensing, signing and updates |
| [0018](0018-quality-and-observability.md) | Testing, CI quality gates and observability |
| [0019](0019-format-v1-encoding-decisions.md) | Format v1 encodings: JSON trees, fixed pack size, compressed indexes |
| [0020](0020-wait-for-idle-deferred.md) | The "wait for idle" condition is deferred to M3 |

New decisions start from [0000-template.md](0000-template.md).
