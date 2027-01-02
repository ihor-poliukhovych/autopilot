---
title: Pause now, and the start after a usage limit
kind: feature
tags: [pool, pause, usage-limit]
status: current
updated: 2026-12-06
sources: [569, 664]
roles: [triage, implementer, reviewer]
---
# Pause now, and the start after a usage limit

- "Pause now" is a person pause with the reason `PoolStateStore.PersonPauseNowReason`. `PoolRunner` cancels
  `stopNow`, the token every running task and the look-ahead triage use; the pipeline then does what it does on
  Ctrl+C (D-059, D-062).
- A usage limit: `PoolRunOptions.ScheduleRestart` is called at the end of the run; the CLI installs
  `ScheduleService.InstallResumeAsync` with `pool run --resume-limit`. `UsageLimitRestart.Decide` says whether
  that start runs, waits or removes its job. See `docs/POOL.md`.
- When the limit has reset and `pool.startCommand` is set, the resume starts that checked script through
  `PoolScriptStarter` (ADR 0344, extends 0293; `LimitResumeStart` in the CLI) and runs no pool itself. It leaves the pause and the
  job: the script's own run lifts the passed pause, and the job removes itself the next day. So a script that dies before its
  run is tried again; one whose process is still alive is not started twice (its claim holds up to 3 days), and when the job finds
  the same pause after an earlier launch it writes the failure file of the resume job, "the last start by the script led to no
  pool run", which the Inbox shows (ADR 0348). A person's pause set meanwhile keeps its reason. `--limit`, `--until` and `--release` are not passed on, and the script must call
  `pool run --unattended`, or the next limit schedules nothing. Unreadable settings start nothing and leave the failure file of
  the resume job (shown in the Inbox). A refused script holds the pool paused with `Not started automatically:`
  and the job is removed. Without the setting the resume runs the pool and says it started without the environment of the earlier run.
- An infrastructure or budget pause recorded by a running unattended pool ends inside the run (task 664): each tick,
  when the pause's `RetryAt` has passed or the record is gone (Resume now, `pool resume`), the run removes the record,
  records `PoolRunEvent.Resume`, goes back to Working and starts new tasks; running tasks are not touched. Only
  unattended runs set `pauseResumable` in `PoolRunner`. A person pause that replaces it is never resumed by the run.
  For a budget pause the budget is checked again before a start, so a used-up budget pauses again (a safe default
  for spending that a person should confirm). The Pool page shows "Resume now" (`pool-resume-sub`) for a paused
  sub-status even without a pause record, except when an account-problem pause already shows the global banner.
- Resume now by hand (D-121, `PoolOperations.ResumeAsync`) also removes the scheduled resume job and its failure file, and, when no run
  holds the project, ends the dead run's paused state with a `Resume` event and starts a new `pool run`. A usage-limit
  pause recorded as `PauseInfrastructure` shows as the usage limit (`usageLimitPause` in `poolstatus.js`).
