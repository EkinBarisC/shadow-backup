# 0002. Rewrite from scratch; archive the legacy implementation

- Status: Accepted
- Date: 2026-12-02

## Context

The original implementation ("Back It Up", WPF, .NET 8) was reviewed and found unsafe as a backup tool:

- **Silent corruption:** incremental patches were keyed by file *name* only. Same-named files in different folders overwrote each other's patches and were patched against the wrong basis.
- **Unverified data:** delta chains were applied with hash checks disabled, and stored checksums were never verified on restore.
- **Crash leaves the set unusable:** the manifest was written before the archive it referenced.
- **Unsafe retention:** periodic full backups deleted all previous versions *before* creating the new one.
- **Swallowed errors:** failures went to `Console.WriteLine` in a GUI process, so runs reported success with missing files.
- **No structure or tests:** a 1,500-line god class mixed format, IO, scheduling, UI state and service location, and there were no tests.

Fixing these requires a new storage format, which breaks compatibility anyway.

## Decision

Start over on `main`. The old code is preserved under the `legacy` tag and the `legacy` branch. Nothing from it is carried over except the product name.

## Consequences

- There is no migration path from legacy backups. This is acceptable because the legacy app has no known users.
- The commit history reads as a redesign of an earlier project.
