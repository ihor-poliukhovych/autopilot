# 0161. A failed test in an untouched file is rerun alone up to three times, and the pool triages an edited text once

## Status

accepted

## Date

2026-12-12

## Context

Task 1000. `DeltaAttemptTests` and two `PoolOverlapModeTests` cases failed at random in full gate runs and rejected
changes that did not touch them (tasks 993, 920, 685, 970, 624). The gate reran the failed tests once, and only
counted them flaky when all of them passed.

`DeltaAttemptTests` showed `[Triage, Triage, Implementer, Reviewer]`, and the cause is in the pool, not in the tests.
After a person edits a task, the triage-ahead step of the pool can triage the new text while the task's own run is
refused as stale. The stale-text path then asked for a triage without waiting for the one ahead and without reading
its stored result. When the triage ahead finished in between, the per-task triage gate was free and the same text was
triaged a second time. How often this happened depended on the machine load.

## Decision

- The stale-text path of the pool waits for the triage ahead of the same task and reads the stored triage first. It
  triages only when none is current. A text is triaged once, and no agent run is counted for a triage that was not made.
- The gate reruns a test that failed on the branch alone, up to 3 times (`GateRerun.MaxReruns`), when the test is in a
  test file the change does not touch: no changed file has a name that is a segment of the test's full name (its
  class). It is flaky when any rerun passes. A test in a changed file is not rerun. A test that fails in every rerun
  stands against the change; the others do not. Without a known change (the base, the check after a slice) the failed
  tests are rerun once, as before.
- The gate log names every rerun and its result: `rerun 2 of 3: <test>: passed|failed`, then the existing
  `flaky, passed when run again alone: ...` line and, for a test that stands, `the failure stands`. A "none" in
  `REJECTED.md` can be checked against these lines.

## Consequences

Good: the pool does not spend an agent run on a second triage of the same text, and a timing failure in an untouched
test file no longer rejects an unrelated change.

Bad: a failing untouched test costs up to three more runs of the filtered tests. A real failure in an untouched file
that the change caused (a changed helper, not a changed test file) is rerun too, and fails in all three reruns.

## Alternatives considered

- Reruns by test count only (the old rule): the failure cannot tell a change that broke a test from timing, so it
  stayed at one rerun to keep real failures cheap. Tying the extra reruns to untouched test files keeps them cheap.
- A lock around the triage in the pool master: the per-task gate exists; the missing part was reading the stored
  result after waiting on the stale path.
