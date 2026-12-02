# 0003. Product scope: personal backup for a single Windows PC

- Status: Accepted
- Date: 2026-12-02

## Context

Backup products cover different ground: personal file backup, multi-machine business agents with a central console, and bare-metal system imaging. Each of these is its own product.

## Decision

Shadow Backup is a "Time Machine for Windows". It backs up the files on one PC to an external disk, a NAS/SMB share or (later) cloud storage, and restores them to any point in time.

- **In scope:** file and folder backup, versioned snapshots, scheduled and event-triggered runs, selective restore.
- **Out of scope:** system images and bare-metal restore, central multi-machine management. The service + API architecture ([0007](0007-process-architecture.md)) leaves room for multi-machine support later.
- **Quality bar:** every feature that ships is complete, fluid and robust. There is no deadline, and correctness comes before schedule.

## Consequences

- The scope allows a complete end-to-end demo, and the product works for real daily use.
