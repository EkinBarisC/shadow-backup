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

## Amendment (2026-12-07): the index cache is keyed by tree ID, in a file of its own

The cache of repository contents that the decision above allows is built in M3 (issue #51), behind `Snapshots.Browse` and later search and file history.

- **Trees keyed by Blob ID.** A tree blob is content-addressed: an unchanged folder has the same tree ID in every snapshot. The cache stores each tree once, with its entries (name, type, size, mtime, link target, subtree, and for files a **content fingerprint**: a hash of the chunk list), and each snapshot only as a row pointing at its root tree. A new snapshot adds only the trees of the folders that changed, plus their ancestors. A tree is added only after all its subtrees, so finding a tree cached ends the walk below it.
- **A file of its own: `index.db`**, beside `state.db` in the locked-down state folder, with its own EF Core context and migrations. Everything in it can be rebuilt from the repositories, so a cache that fails SQLite's integrity check, lacks a table or was made by a newer version is deleted and created again when the service starts. Plans and run history never share its fate.
- **Filling:** a background indexer at background priority reconciles one repository at a time: when the service starts (all of them), when a repository is added, attached or removed, when a backup, forget or prune of it ends, and when a browse meets a snapshot not indexed yet. A reconcile indexes the missing snapshots (newest first), drops the ones the repository no longer has (forget, prune, another machine) and deletes the trees no cached snapshot reaches.
- **Correctness:** the repository still decides which snapshots exist and who may see them; `Browse` resolves the snapshot from the repository's snapshot list with the owner rules of ADR 0008, then reads trees from the cache, or from the repository for a snapshot not indexed yet (and the reply says the index is still building). A browse never differs from reading the repository, only its speed does.
- **Privacy:** the cache holds names, sizes and times of every registered repository's snapshots, never content. It stays for a repository whose key was forgotten (the service cannot refresh it then) and goes when the registration is removed.

### Search (issue #53)

- **Names once, in an FTS5 trigram index.** Every distinct entry name is stored once (`Names`) with its folded form (lower case, and the Turkish I, İ, ı and i one letter), and `NameSearch` indexes the folded forms with SQLite's trigram tokenizer, so a substring or the literal runs of a `*`/`?` pattern find candidate names without reading them all; each candidate is then checked against the pattern itself, so the index only narrows. Folding the same way for every caller keeps the cache independent of anyone's language.
- **Paths are rebuilt upwards.** A matching name's entries are found by name, and their paths are built from each entry's tree up through every folder that holds it to the snapshots whose root it reaches, so a tree shared by many snapshots is still searched once.
- **The repository still decides.** The snapshots searched are the repository's snapshot list filtered by owner (ADR 0008), plan and time; cached rows of other snapshots are ignored, and snapshots not indexed yet are walked in the repository (the reply says the index is still building). Each hit is one path with every snapshot that holds it, and results stream name by name, so a hit arrives complete.
- The migration that added this empties the cache once, so the indexer caches every tree again with its names.

### Prototype (before the rest was built)

A generated history of 1,000,000 files in a two-level folder tree plus one flat folder of 100,000 files, 300 snapshots, 200 files changed at random between snapshots (`IndexPrototype`, `dotnet run -c Release --project benchmarks/ShadowBackup.Benchmarks -- index-prototype`), on a desktop NVMe disk:

| Folder shape | Distinct trees / entries | First snapshot | Each later one | Cache size | Drop 150 snapshots + collect trees |
|---|---|---|---|---|---|
| 100 files per folder (10,000 folders) | 95,829 / 9.7 M | 3.2 s | 115 ms | 749 MiB | 10 s |
| 1,000 files per folder (900 folders) | 64,099 / 54.9 M | 2.7 s | 582 ms | 4.9 GiB | 77 s |

A page of 1,000 entries of the 100,000-entry folder reads in under 3 ms anywhere in the folder, and 1,000 lookups by name (what `changed` costs per page) take about 20 ms. The size grows with how many folders change and how big they are, not with the number of snapshots: a change rewrites its folder's whole listing. Changes scattered over large folders are the worst case. If real repositories come near it, the next step is to share runs of entries between versions of a large folder; for typical folders the tree-keyed design holds. `IndexCacheBenchmarks` measures indexing and browsing at a smaller scale with BenchmarkDotNet.
