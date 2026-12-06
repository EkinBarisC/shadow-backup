# Vss.Net

Volume Shadow Copy (VSS) snapshots from managed code. Take one shadow copy set for some volumes, read files
through it (including files other programs hold open with no sharing), and delete it on dispose.

- Source-generated COM interop (`[GeneratedComInterface]`, `[LibraryImport]`) over `vssapi.dll`. No C++/CLI, no
  native binaries: one assembly runs on **x64 and ARM64**, and it is **trim- and AOT-compatible**.
- Every set is a **copy backup** (`VSS_BT_COPY`) with no components selected, so the backup history that other
  backup software and application writers (SQL Server, Exchange, …) keep is never disturbed.
- Failures surface as typed exceptions carrying the VSS error and, where VSS reports them, the failing writers.

Requires Windows and an **elevated process** (administrator or backup operator). .NET 10.

## Usage

```csharp
using Vss.Net;

var requester = new VssRequester(new VssRequesterOptions { Name = "MyBackupTool" });

// At startup: remove sets an earlier run of this program left behind (for example after a crash).
await requester.DeleteOrphanedSetsAsync();

// One set, taken at a single moment, covering every volume the paths live on.
await using var set = await requester.CreateSnapshotSetAsync([@"C:\Users\me", @"D:\Projects"], cancellationToken);

// \\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy7\Users\me\Outlook.pst
var shadowPath = set.MapPath(@"C:\Users\me\Outlook.pst");
using var stream = File.OpenRead(shadowPath);
// Disposing the set deletes its shadow copies, also after a failure or cancellation.
```

## API

| Member | What it does |
|---|---|
| `VssRequester.CreateSnapshotSetAsync(paths, ct)` | Runs the full requester flow and returns a `VssSnapshotSet`. Any path on a volume selects that volume. While another shadow copy is being created (by any program), it waits and retries for up to `VssRequesterOptions.SnapshotInProgressWait` (2 minutes by default). Cancellation cancels the pending VSS operation and deletes the partial set. |
| `VssSnapshotSet.MapPath(path)` / `TryMapPath` | Maps an original path to the same path inside its volume's shadow copy. |
| `VssSnapshotSet.Snapshots` | One `VssSnapshot` per volume: the volume GUID path, the shadow copy device and the creation time. |
| `VssSnapshotSet.Dispose` / `DisposeAsync` | Deletes the set. Never throws. |
| `VssRequester.GetOrphanedSetsAsync` / `DeleteOrphanedSetsAsync` | Lists or deletes sets recorded under the same requester name that still exist but are not held by this instance. |

### Orphans

Each set is recorded under `%ProgramData%\Vss.Net\<Name>` (or `VssRequesterOptions.StateDirectory`) from the
moment it is started until it is deleted. A recorded set that still exists but that this `VssRequester` instance
did not create is an orphan. Sets of other programs, and of other requester names, are never touched. Use one
`VssRequester` per program run.

Shadow copies are taken in the backup context, which is non-persistent: VSS also releases them when the requester
process exits, so orphans are rare, but cleanup covers the cases where that does not happen.

### Errors

`VssException` carries the HRESULT (`HResult`), its `vsserror.h` name (`ErrorName`), the step that failed
(`Operation`) and the writers that reported a failure (`FailedWriters`). Common causes have subclasses:

- `VssAccessDeniedException`: the process is not elevated.
- `VssVolumeNotSupportedException`: the volume cannot be shadow-copied (network, FAT, …).
- `VssSnapshotInProgressException`: another shadow copy was still being created after `SnapshotInProgressWait`.
- `VssWriterException`: a writer failed or did not respond.

## Requester flow

`CreateVssBackupComponents` → `InitializeForBackup` → `SetContext(VSS_CTX_BACKUP)` → `GatherWriterMetadata` →
`StartSnapshotSet` → `AddToSnapshotSet` (per volume) → `SetBackupState(VSS_BT_COPY, no components)` →
`PrepareForBackup` → `DoSnapshotSet` → `GetSnapshotProperties`. Dispose runs `BackupComplete` and
`DeleteSnapshots`. A failure in the flow runs `AbortBackup` and deletes the partial set.

## Interop notes

The COM interfaces are declared by hand from the Windows SDK headers (`vsbackup.h`, `vss.h`) as
`[GeneratedComInterface]`s; CsWin32 projects VSS either as built-in `[ComImport]` interop, which is not
trim/AOT-safe, or as raw vtable structs. Every method returns its HRESULT so the library can map it.

## Tests

`Vss.Net.Tests` drive the public API against the real VSS service. Taking a shadow copy needs elevation, so those
tests skip dynamically (xUnit v3) in a non-elevated process; a standard-user test checks the typed access-denied
error instead.
