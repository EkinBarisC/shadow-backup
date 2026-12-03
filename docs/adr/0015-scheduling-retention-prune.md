# 0015. Scheduling, triggers, retention and prune

- Status: Accepted
- Date: 2026-12-02

## Context

The legacy app scheduled runs through Task Scheduler. Its periodic full backup deleted every old version *before* the new one existed. The new design needs its own scheduling, a retention policy, and a way to remove old data that cannot lose data if it crashes.

## Decision

**Scheduling** is owned by the service. There is no Task Scheduler.

- **Triggers:**
  - Every N minutes or hours.
  - Daily or weekly at a set time.
  - Manual "back up now".
  - **On destination drive connect.** A removable disk is recognized by its volume GUID through device notifications.
- **Catch-up:** a run missed because the PC was off or asleep starts after boot or resume.
- **Conditions:**
  - Skip when on battery.
  - Skip cloud destinations on metered connections.
  - Optionally wait for idle.
- **Priority and bandwidth:**
  - Scheduled runs use **background priority** for IO and CPU. Manual runs use normal priority.
  - Cloud destinations support a bandwidth limit.

**Retention** is a GFS policy per plan, editable per plan. Defaults:

- Hourly snapshots for the last 24 hours.
- Daily snapshots for the last 30 days.
- Weekly snapshots for the last 12 weeks.
- Monthly snapshots for the last 5 years.
- Yearly snapshots forever.
- The last N snapshots are always kept.
- When the destination is nearly full, the oldest snapshots are thinned first.

The policy is applied by a forget of the plan's own snapshots after each backup of the plan that **Succeeded**. A backup that completed with warnings does not trigger it: it may have missed files that an older snapshot still holds.

**Prune** runs in two phases under an exclusive lock:

1. Mark the data referenced by the snapshots being kept.
2. Repack partially used packs.
3. Write new index files.
4. Only then delete obsolete packs and indexes.

A crash at any step leaves a valid repository.

## Consequences

- The legacy failure mode, deleting old versions before the new one exists, cannot happen by construction.
