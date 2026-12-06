# 0047. Unreached task merges are carried into a new integration branch

## Status

accepted

## Date

2026-12-05

## Context

Issue #207. Tasks 691 and 692 passed the gate and were merged into `integration/20261127`, which was never opened as a
final PR. `autopilot pool integration new` (`IntegrationService.StartNew`) dropped the stored branch, and the next run
started `integration/20261204` from the base branch. The two tasks were in no visible state and were moved to main by
hand. This extends ADR 0024, which made the integration branch and never said what happens to its merges when the
branch is dropped.

## Decision

- When `EnsureBranchAsync` creates a new integration branch (also a group run's `newBranchName`), every task branch
  recorded in `pool_integration_merges` for an earlier branch of the project is merged into it with `MergeAsync` (the
  usual merge and build and test check), oldest first. A stored branch that already exists carries nothing.
- A task is not carried when its recorded commit is already an ancestor of the resolved base ref, or when the new
  branch already holds the task branch. A task branch recorded several times is carried once. A carried task gets a
  merge row under the new branch, so `Info().Merges` and the final PR text show it.
- A carry that conflicts or fails the check leaves the new branch where it was (`MergeAsync` undoes it). A task branch
  that no longer exists cannot be carried. In both cases the task is added to the pool again with a pool note that says
  why. Nothing is dropped silently.
- A carry that is stopped partway (Ctrl+C, Pause now, an unexpected error) is finished by the next run: the new branch
  is marked carry-pending (table `pool_integration_carry_pending`, created on use) when it is stored, and the mark is
  cleared only after the whole carry ended. While it is set, `EnsureBranchAsync` runs the carry again on the stored
  branch; the ancestor and already-holds checks make that safe.
- `IntegrationService.LastCarry` reports the carried tasks and the tasks put back; `pool run` prints both.

## Consequences

Good: gated work is not lost when a person starts a new integration branch, and no new agent run is needed.

Bad: a carry runs the build and test check once per task before the pool starts, so the start is slower. A final PR
that was squash merged leaves the recorded commit outside the base branch; its carry then merges the same changes
again, which may conflict and put the task back in the pool.

## Alternatives considered

- Put every unreached task back in the pool: repeats agent runs for work that already passed the gate.
- Only show them to a person: the work stays forgotten until someone acts.
