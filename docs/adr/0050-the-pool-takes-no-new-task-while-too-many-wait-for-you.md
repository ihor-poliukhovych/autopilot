# 0050. The pool takes no new task while too many tasks wait for you

## Status

accepted

## Date

2026-12-06

## Context

Task 680. An unattended pool keeps taking tasks while earlier ones pile up for a person: parked tasks, agent failures
and questions only a person can answer. The person's review load grows without a bound, and every new task adds to
the queue they must clear. The Pool page already has one number for it, the `you` group of `PoolWaiting`, shown on the
tile, the bar and in the Inbox.

## Decision

- A per-project setting `pool.maxWaitingForYou` (int, default 0; 0 is off; a negative value is a config problem).
- Before `PoolRunner` starts a task it works out the `you` count with `PoolWaiting.ClassifyQueue` and `Count` over the
  data it already has: parked records, agent failures and tasks that need an answer. It reads nothing when the setting
  is 0, so behaviour is unchanged.
- At or above the limit no new task starts. The task is not parked: it stays queued with a slot wait text that starts
  with `PoolWaiting.ReviewLimitPrefix`, the way the decision limit (ADR 0045) holds a task. `Classify` puts that text in
  the Pool group with the new code `review-limit`, so a held task never adds to the count that holds it.
- Tasks that already run go on and can finish and merge. The count is read again on each pass, so queued tasks start in
  the same run when it falls below the limit. Dependents of a held task keep waiting for it.
- Unlike the decision window, the run does not wait for a person: when nothing runs and the limit still holds, the run
  ends and the held tasks stay queued for the next run.

## Consequences

Good: the review load has a ceiling that a person sets; nothing is parked or lost by it, and the page says why a task
waits. A wrong group for a new park reason now also stops or frees the pool.

Bad: a limit that is set too low and never cleared leaves the queue idle until a person acts; the run does not
restart by itself.

## Alternatives considered

- Park the held tasks: a park would count in the `you` group and keep the limit reached forever.
- Wait inside the run until the count falls, as for the decision window: that wait ends by itself, while this one
  needs a person, so the run could hold the project lock without a bound.
- Pause the pool: it would also stop work that needs no person and that is already running.
