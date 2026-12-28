# 0291. A running pool switches to a new integration branch at its next merge

## Status

accepted

## Date

2026-12-28

## Context

Issue #929. A person merges the final PR and runs `autopilot pool integration new` while `pool run` is still working.
The command removes the stored branch, and the running pool did not create a new one: the next task at the merge step
ended with `There is no integration branch yet.` and was parked, and every task that depended on it was parked too.
ADR 0102 says a pool run covers one release and its integration branch is fixed at start. That contract made the
running pool unable to follow `pool integration new`, although the work of the task was complete and reviewed.

## Decision

- ADR 0102's "fixed at start" is changed for this one case: the branch of a running pool is fixed until the stored
  branch is removed by `pool integration new`. ADR 0102 itself is not edited.
- When integration is on and no branch is stored, `IntegrationService.MergeAsync` first calls `EnsureBranchAsync`, under
  its own lock so that two merges create one branch. The new branch is cut from the base branch (`<remote>/<base>` when
  the local one is behind) and the tasks merged earlier but not reached by the base are carried into it, as at the start
  of `pool run` (ADR 0048). The task that triggered it is then merged into the new branch.
- Tasks the running pool starts after the switch are cut from the new branch (`AutopilotPipeline.BaseBranchNow` reads
  the stored branch before each use of the base), and tasks already running catch up from and merge into the new branch.
- The merge result carries the lines "switched to ...", "Carried into ..." and "Put back in the pool ..."
  (`IntegrationResult.SwitchNotes`); the pool writes them as a pool event `IntegrationSwitch`.
- `pool integration new` prints that a running pool switches at its next merge and does not need to be started again.
- A release-scoped branch is handled by the same code: its row is removed by `pool integration new --release` and made
  again from the release branch.

## Consequences

Good: `pool integration new` no longer needs `pool pause --now`, `pool unpark` and a new `pool run`; no task is parked
only because a branch is missing.

Bad: until the next merge the running pool still holds the old base for tasks it starts; they catch up from the new
branch when it exists. A switch makes the merge that triggers it slower by the carry's build and test checks.

## Alternatives considered

- Only print that the pool must be started again, and make the merge wait: leaves tasks idle until a person acts.
- Create the branch inside `pool integration new`: the command would run builds and tests while a pool is merging.
