---
title: A merge waits when the integration branch is checked out elsewhere
kind: feature
tags: [pool, merge, integration-branch, park-code, budget, doctor]
status: current
updated: 2026-12-06
sources: [762]
roles: [triage, implementer, reviewer]
---
# A merge waits when the integration branch is checked out elsewhere

A person who checks out the integration branch in a folder of their own blocks the pool's merge. That is never a
failure of a task (ADR 0051, D-105). The rule for people and the commands for a manual merge: `CONTRIBUTING.md`,
"Integration and pool branches".

## How it works

- **One check.** `IntegrationService.BusyFolderAsync` reads `git worktree list` and leaves out the pool's own merge
  checkouts (`@integration`, `@integration-check`). The sentence is `IntegrationBranchBusyException.Text`.
- **Preflight.** `EnsureBranchAsync` throws `IntegrationBranchBusyException` before the carry and before any task;
  `pool run` prints it and exits with a failure. `DoctorCommand.IntegrationBranchCheckAsync` is the doctor line
  (FAIL, OK, or SKIP when there is no branch yet).
- **At the merge.** `MergeLockedAsync` throws the same exception. `PipelinePoolTasks.IntegrateAsync` writes
  `MergeWaiting` (the task branch) into the run's `checkpoint.json` and keeps `GatedHead`. `PoolRunner` parks the task
  with `ParkCode.MergeWaiting` and the published result: no `CountFailure`, the run row says `published`.
- **Merge only.** `WorkOnceAsync` asks `IPoolTasks.GatedEarlierAsync` right after `FinishedEarlierAsync`, and only for a run
  of the run model (ADR 0202) that was waiting to merge, stopped, or parked with `ParkCode.MergeWaiting`; a task with no run
  row is always asked. A result
  skips the leftovers clean-up, the budget end, triage and `reserve`, and enters the loop at the merge step.
  `GatedEarlierAsync` answers only when the task text hash is the same and the task branch is at `GatedHead`.
- **Re-check.** `MergeWaiting` is an infrastructure park with `EveryPark`, so `PoolParkedRecheck` puts it back after
  `MinInfrastructureWait`, within the daily cap, and does not start the budget end for it.

## Traps

- `GatedHead` alone does not mean "published": it is written before the publish step. Only `MergeWaiting`, written
  after a merge was tried, allows the merge-only pass.
- The merge-only pass must not call `ReleaseLeftoversAsync`: it would rename the task branch to `-attempt-N`.
- When the integration branch moved meanwhile, the merge itself builds and tests the result or reports a conflict;
  a conflict leads to a [delta attempt](delta-attempt.md) and uses a run, as for any task.
- The check does not see the project folder itself (`WorktreesOfBranchAsync` leaves it out) or a detached checkout.
- The re-check only runs in Autopilot mode. Otherwise a person puts the task back.
