# 0037. A failed helper run or a held lock does not use a task's retry

## Status

accepted

## Date

2026-12-05

## Context

Task 745. In one week of pool data 58 failures were "the master run failed, so the failure is treated as the task's
own", 24 tasks were parked because the master did not decide (its run failed), and 16 were parked at once because a
file of the task was in use by another process. In none of them did the task do anything wrong: a helper run (the pool
master or triage) gave no structured answer, or another process held a file or a git lock for a moment. The task still
used a retry or waited for a person, and the re-check put a lock park back only once in the task's life.

Conductor (conductor-oss/conductor) tells a retriable failure from a terminal one and retries the retriable ones with a
capped backoff and jitter. ADR 0034 already keeps a gate timeout from being the task's failure.

## Decision

Two new failure kinds, each a row of `pool.onFailure.steps`, whose tries never use the task's retries:

- `helperFailure` (default 2 retries): a master or triage run that failed without a structured answer is asked again
  after 30 s, then 2 min, plus up to a fifth more as jitter. The master's verdict is a new `FailureKind.Helper`, not
  `Task`. When every try failed, the pool pauses as for infrastructure, for the row's `waitMinutes` (default
  `pauseMinutes`), and records no failure decision. At most `pool.onFailure.maxHelperPauses` (default 3, 0 to 10) such
  pauses in a row per task; one more parks the task with the new park code `HelperFailed`.
- `transientLock` (default 2 retries): a sharing or lock violation (`IOException`), or a git lock file that is still
  there, makes the pool try the same task again after 30 s, then 2 min (10 min for a third retry, if configured), plus
  jitter. After the last try the task is parked with the existing code `TransientLock`.

In the park-code table both `TransientLock` and `HelperFailed` are infrastructure parks the re-check puts back after
**each** park (within the daily cap of put-backs), not once in the task's life, and without a fresh set of retries:
the failure count the task had stays. The page shows them in the pool group, not as waiting for a person. Other
infrastructure parks (a merge undone for an infrastructure error) keep the once rule.

## Consequences

Good: a task is no longer blamed or parked for a helper that did not answer or a lock that was gone a minute later. The
pauses are bounded: a few tries per task, a cap on free pauses in a row, and the re-check's daily cap.

Bad: a master that keeps failing for one task costs up to three runs per look and pauses the pool up to three times
before that task is parked. A lock that never goes away costs a re-check put-back twice a day until a person looks.
The pool may wait up to about three minutes inside a task slot while it waits for a lock or the master.

## Alternatives considered

- Keep treating a master without an answer as the task's own failure: it used 58 retries in a week for nothing.
- Pause the pool without a cap: a master that always fails for one task would pause the pool forever.
- Put lock parks back once, as before: 16 tasks waited for a person for a lock that was long gone.
