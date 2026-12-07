# 0020. The "wait for idle" condition is deferred to M3

- Status: Accepted (M2); built in M3 as described under "As built in M3"
- Date: 2026-12-02

## Context

ADR 0015 lists "optionally wait for idle" among a plan's conditions. M2 builds the scheduler in the service, which runs as LocalSystem in session 0.

Windows measures idle time per interactive session. `GetLastInputInfo` reports the input of the session the caller runs in, so in session 0 it never sees the user's keyboard or mouse. Task Scheduler's idle trigger depends on its own system component, which the service does not use (ADR 0015). Guessing idle from CPU or disk load would start backups while someone reads or watches a video, and hold them back during unattended work.

## Decision

M2 ships without the idle condition. The plan model has no idle field yet, so nothing claims to honour it.

M3 adds the tray app, which runs in the user's session. It reports the session's input idle time to the service, and the idle condition is built on that report. A plan that waits for idle while no tray app reports for its owner's session runs as if the condition were not set, and the run records a warning saying so.

The other M2 conditions are unaffected: "not on battery" is implemented, and "not on a metered connection" is in the model but only applies to cloud destinations, which arrive in M5.

## As built in M3

- **Reports.** `Presence.ReportIdle` is a client stream any member may open. The tray app (never an elevated, window-only instance) opens it after each handshake with the service and sends `IdleReport { session_id, idle_seconds }` at once, every 30 seconds, and as soon as the user comes back after being away (it looks at `GetLastInputInfo` every 5 seconds). Reports count for the calling account only, whatever session ID they name. A session counts from its first report until its stream closes (the tray app exits, or the connection drops); the service keeps reports in memory only.
- **Seam.** The scheduler reads an `IIdleSource`: per owner SID, how long each reporting session has been idle now. Between reports a session's idle time grows with the clock, so the scheduler can compute when a waiting run's owner reaches the idle time and wake then. Any report, connect or disconnect wakes the scheduler for a pass.
- **Plans.** `PlanConditions` gains `wait_for_idle`, `idle_minutes` (default 10, at most a day) and `idle_max_wait_minutes` (default 240, at most a week); 0 when saving means the default, and saved plans always carry the values. The state migration `WaitForIdle` adds them (existing plans: off, 10, 240). The CLI has `--wait-for-idle`, `--idle-for` and `--idle-max-wait`; the plan editor has a check box and two number boxes.
- **Scheduling.** A due scheduled or catch-up run of a plan with the condition, once no other condition holds it back:
  - starts when every reporting session of the owner has been idle for `idle_minutes`;
  - otherwise waits (`PlanInfo.waiting_reason = IDLE`). Unlike battery and a disconnected disk, waiting for idle records no Skipped run, because the run will start: when the owner is idle, or
  - after `idle_max_wait_minutes` from when it came due (including time it waited for another condition), when it starts anyway; `RunInfo.trigger_details` says how long it waited. This is not a warning;
  - starts at once when no session of the owner reports, with a warning saying so. That warning says nothing about the files backed up, so unlike other warnings it does not stop the plan's retention policy being applied after the backup.
- **Never waits:** manual runs ("Back up now", `plan run`), drive-connect runs (the user just connected the disk to back up to it), the forget after a backup, and maintenance runs. A run that started never stops because the user came back; background priority (ADR 0015) limits its cost.

## Consequences

- Scheduled runs in M2 can start while the user is working. Background CPU and IO priority (ADR 0015) limits the cost.
- M3 must add the idle field to plans, a migration, the tray-to-service report, and the "no reporter" warning. (Done; see "As built in M3".)
- With a tray app running, the service runs a scheduler pass every 30 seconds per session (one per report). Passes are cheap reads of the state database.
- Right after a boot, a catch-up run of a plan that waits for idle usually starts before the tray app signs in and reports, so it starts with the "no reporter" warning.
