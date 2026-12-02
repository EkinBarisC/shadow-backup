# 0020. The "wait for idle" condition is deferred to M3

- Status: Accepted
- Date: 2026-12-02

## Context

ADR 0015 lists "optionally wait for idle" among a plan's conditions. M2 builds the scheduler in the service, which runs as LocalSystem in session 0.

Windows measures idle time per interactive session. `GetLastInputInfo` reports the input of the session the caller runs in, so in session 0 it never sees the user's keyboard or mouse. Task Scheduler's idle trigger depends on its own system component, which the service does not use (ADR 0015). Guessing idle from CPU or disk load would start backups while someone reads or watches a video, and hold them back during unattended work.

## Decision

M2 ships without the idle condition. The plan model has no idle field yet, so nothing claims to honour it.

M3 adds the tray app, which runs in the user's session. It reports the session's input idle time to the service, and the idle condition is built on that report. A plan that waits for idle while no tray app reports for its owner's session runs as if the condition were not set, and the run records a warning saying so.

The other M2 conditions are unaffected: "not on battery" is implemented, and "not on a metered connection" is in the model but only applies to cloud destinations, which arrive in M5.

## Consequences

- Scheduled runs in M2 can start while the user is working. Background CPU and IO priority (ADR 0015) limits the cost.
- M3 must add the idle field to plans, a migration, the tray-to-service report, and the "no reporter" warning.
