# 0012. Service state in SQLite via EF Core

- Status: Accepted
- Date: 2026-12-02

## Context

The legacy app kept its state in a text file of paths. The new service needs durable local state for:

- Plans.
- Schedule state (last and next run).
- Run history and warnings.
- Trigger registrations.
- A cache of repository indexes, for fast browsing and search.

## Decision

- **SQLite + EF Core 10** with migrations, stored under `%ProgramData%\ShadowBackup`.
- The **repository is the source of truth** for snapshots. Anything the database holds about repository contents is a cache and can be rebuilt from the repository.
- Plans and run history exist only locally. Each snapshot is tagged with the plan name, plan ID and host, so plans can be recognized when a repository is reattached.

## Consequences

- History queries, search and filtering are simple.
- Schema changes go through migrations, which are tested in CI.
