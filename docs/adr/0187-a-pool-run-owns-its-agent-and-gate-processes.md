# 0187. A pool run owns its agent and gate processes and ends them when it stops

## Status

accepted

## Date

2026-12-15

## Context

Issue #600. `claude` and the build and test commands (`dotnet`, `node`) were started with no Job Object and no process group. A stopped
or killed pool left them running, and they held files in task worktrees: "file in use by another process" was one of the most frequent
reasons a run did not publish. `docs/SAFETY.md` asked the person to look for such processes by hand.

## Decision

- A pool run creates one `ProcessContainment` (`src/Autopilot.Core/Process`). It is current for the whole run (an async-local), so
  the look-ahead triage, every task, the agents (`ClaudeCodeRunner`) and every gate command (`ProcessRunner`, `ShellRunner`) start inside it.
- Windows: the containment is a Job Object with `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`. When the pool process is killed the handle closes
  and the system ends every process of the job.
- macOS and Linux: each child starts as the leader of its own process group (perl's `setsid`, present on both systems; without perl the
  child starts as before). The group ids are recorded in `<project folder>/containment/run-<pid>.txt` with the owner's start time. The next
  pool start ends the recorded groups of a run whose owner is dead, by id only; a group that is gone is skipped without error.
- At the end of a run (normal end, Stop, Pause now, an error) the containment is disposed: the job or every group is ended.
- Only processes the pool started are touched, by the job handle or the group id it owns. Nothing is ended by process name.
- Option 3 of the item (a watchdog process) is not built.

## Consequences

Good: Stop leaves no agent or test process; a killed pool on Windows leaves none either, so the next run finds the worktree free.

Bad: on macOS and Linux a killed pool leaves its processes until the next pool start, and a process that leaves its group itself
(a daemon calling `setsid`) is not reached. A build server that a command started on purpose (for example `dotnet` build servers) ends with the run.
A process can run for a moment between its start and its assignment to the job. One containment serves a whole run, so a single
slot is still ended by the existing cancellation kill of its process tree, not by its own job.

## Alternatives considered

- A job or group per task slot: ends one slot exactly, but the look-ahead triage and the pool master need a run-wide one anyway.
- A watchdog process that ends the tree when the pool dies: a second process to start, monitor and stop; out of scope by decision.
- Ending processes found by name: could end a person's own processes.
