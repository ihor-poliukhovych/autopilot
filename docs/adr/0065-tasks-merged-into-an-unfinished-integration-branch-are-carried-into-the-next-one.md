# 0065. Tasks merged into an unfinished integration branch are carried into the next one

## Status

proposed

## Date

2026-12-06

## Context

Task 773 (GitHub issue #207). On 3 Dec 2026 the pool merged tasks 691 and 692 into the local integration branch
`integration/20261127`. That branch was not pushed again and got no final PR. The stored branch was then dropped
(`IntegrationService.StartNew`, `autopilot pool integration new`), which only deletes the `pool_integration` row. The
next run cut `integration/20261204` from the base branch, and its final PR reached main without 691 and 692. The two
tasks were then in no visible state: not in the pool, not parked, not in drafts, still open. `autopilot task
close-merged` did not catch it, because it looks for the task branch commit in main. They were moved to main by hand
in #203.

## Decision

When a new integration branch is created, each task recorded in `pool_integration_merges` for the earlier branch whose
commit never reached the base branch is merged into the new branch, with the usual merge and check. A task whose carry
conflicts or fails is put back in the pool. No new agent run is made for a carry that merges cleanly. (Answer of the
pool master to task 773, option 1.)

## Consequences

Good: gated work is never lost silently when a stored branch is dropped; a carry costs no agent run; a failed carry
makes the task visible again in the pool instead of nowhere.

Bad: dropping a branch no longer means "start from the base branch only"; a person who wanted to throw away the
unmerged tasks must close them or take them out. A task put back after a failed carry runs again from the start of
the pipeline and costs agent runs.

## Alternatives considered

- Put every unreached task back in the pool: rejected, it reruns gated work for no reason.
- Only show the unreached tasks to a person: rejected as the default, it still needs a person for work the pool can
  carry itself.
- Keep today's behaviour: the issue shows the cost, two gated tasks lost without a warning.
