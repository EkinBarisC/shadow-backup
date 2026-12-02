# 0007. Windows Service + gRPC over named pipes + GUI + CLI

- Status: Accepted
- Date: 2026-12-02

## Context

The legacy app ran its GUI elevated and relied on Task Scheduler. This design has to meet three requirements:

- VSS needs administrative rights.
- Scheduled runs must happen even when nobody is logged in.
- The GUI should not require elevation.

## Decision

- **ShadowBackup.Service** is a .NET Worker Service (Generic Host, DI) that runs as **LocalSystem**. It owns the engine, VSS, the scheduler, triggers and local state.
- **ShadowBackup.App** (WinUI) and **ShadowBackup.Cli** run as the normal user.
  - They talk to the service over **gRPC on a named pipe**: Kestrel `ListenNamedPipe` on the server, `Grpc.Net.Client` with a `NamedPipeClientStream` connect callback on the client.
  - Progress and events arrive as server streams.
- **Pipe security:**
  - The pipe is created with `CurrentUserOnly = false` and an explicit `PipeSecurity` built from well-known SIDs.
  - The service account gets `ReadWrite | CreateNewInstance`.
  - Members of a local **"Shadow Backup Users"** group get `ReadWrite` only. The installer creates the group and adds the installing user.
  - Without `CreateNewInstance`, a client cannot stand up a rogue server that impersonates the service while it runs.
  - While the service is stopped anyone may create a pipe by its name, so clients check the server before sending anything: the service sets its own account as the pipe's owner, and a client refuses a pipe not owned by the service account (LocalSystem; tests that host the service in-process name their own account). No standard user can make another account a pipe's owner.
  - Pipe ACLs only control who can connect. Each call is authorized in the service ([0008](0008-security-model.md)).
- Clients connect with `TokenImpersonationLevel.Impersonation`, so the service can identify the caller and impersonate them.

## Consequences

- The GUI never needs elevation, and backups run with no user logged in.
- The `.proto` contracts in `ShadowBackup.Contracts` are the single API surface for the GUI and the CLI.
- The service cannot show toasts, so the GUI does it ([0011](0011-ui-winui.md)).
- **Offline mode** (`--offline`) keeps the CLI usable without the service: every repository command (init, backup, snapshots, ls, restore, verify, forget, prune, locks, key) opens the folder in-process exactly as before the service existed, and nothing is recorded in run history. Service-only commands (plans, runs, repo, service) refuse it. Offline `backup` takes a VSS shadow copy only when the CLI runs elevated; otherwise it reads live files without a warning, as in M1.
