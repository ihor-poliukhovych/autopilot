---
title: Pause now, and the start after a usage limit
kind: feature
tags: [pool, pause, usage-limit]
status: current
updated: 2026-11-30
sources: [569]
roles: [triage, implementer, reviewer]
---
# Pause now, and the start after a usage limit

- "Pause now" is a person pause with the reason `PoolStateStore.PersonPauseNowReason`. `PoolRunner` cancels
  `stopNow`, the token every running task and the look-ahead triage use; the pipeline then does what it does on
  Ctrl+C (D-059, D-062).
- A usage limit: `PoolRunOptions.ScheduleRestart` is called at the end of the run; the CLI installs
  `ScheduleService.InstallResumeAsync` with `pool run --resume-limit`. `UsageLimitRestart.Decide` says whether
  that start runs, waits or removes its job. See `docs/POOL.md`.
