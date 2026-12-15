# 0189. A test that passes only on a rerun is a warning, and a repeat files one fix task

## Status

accepted

## Date

2026-12-15

## Context

ADR 0161 reruns a failed test in an untouched file alone, up to three times, and passes the gate when a rerun passes. That
count was invisible: a race the change introduced in code the test runs could hide behind a rerun, and a test that was
flaky in every run was never fixed. This record adds to ADR 0161 and does not change it.

## Decision

- The gate still passes such a run. Its decision carries the warning `tests.flaky` ("flaky: N test(s) failed and passed only when
  run again alone: names"), which shows in the gate report (`gate.json`, the facts), in `PULL_REQUEST.md` and the pull request
  description. A run in which every test passed the first time has no warning.
- The Inbox shows one item of kind `flaky` per task, naming the task and the tests. A person confirms by dismissing it; a newer
  flaky run of the task shows it again.
- Each run with flaky passes counts each test name once, in `flaky-tests.json` in the project folder of the workspace. When a
  test reaches 3 such runs, one fix task is filed for it. While that task is open, more flaky passes of the test do not file a second task. A test with a closed fix task that is flaky again gets a new one.

## Consequences

Good: a flaky pass is seen by a person, and a test that keeps being flaky gets exactly one task.

Bad: a run with a flaky pass shows a warning that someone must look at; the count lives in a new file and is not migrated.

## Alternatives considered

- Stop the run until a person confirms: it blocks every run for a known, tolerated cause; the warning and the Inbox item give the
  same view without the stop.
- Count in the workspace database: needs a migration for a small list; a file next to `base-red.json` is enough.
