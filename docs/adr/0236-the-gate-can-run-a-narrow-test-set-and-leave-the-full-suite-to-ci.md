# 0236. The gate can run a narrow test set and leave the full suite to CI

## Status

accepted

## Date

2026-12-20

## Context

Issue 783, task 1148. One pool task spent 30 to 40 minutes in the gate: a full Web test run on the head, a wait for another
task's base build, then the base build and tests. With four slots a pass over nine tasks took most of a day, and every hour a
pull request waits makes a conflict with main more likely. Projects whose pull requests are checked by CI before merge run the
full suite there anyway.

## Decision

- `gate.scope` accepts a third value, `ci` (`GateScopes.Ci`). It is opt-in; `full` stays the default, and `full` and `affected`
  behave exactly as before.
- With `ci` the gate builds the solution once and runs the affected test projects (the `affected` selection, ADR 0071, 0165) with
  a class-level filter: the test classes that cover a changed class (named `<Class>Tests` or `<Class>Test`, or whose file names
  the class), plus the test classes the change added or changed. A change that cannot be mapped to a class (a file that is not C#,
  a changed test helper) leaves its test projects unfiltered; a docs-only change builds and runs no tests; a change no test
  class covers builds and runs no tests, and the log says which projects no test covers. The same filter runs on the base, so the
  counts compare.
- The gate facts (`gate.json`: `testFilters`, `baseResultSource`) and the gate log (`== gate-ci:` lines) list the filter used and
  say where the base result came from: a fresh run, the cache for that base tree, or the run of another task. A base result that
  already exists for the base tree (the cache key includes the filter) is used at once and records no `gate-wait`.
- The full suite moves to required CI on the pull request. With `ci` the pool does not merge a task into the integration branch
  until the CI checks of its pull request are green (`ICiChecksSource`, read with `gh pr view <branch> --json
  statusCheckRollup`). Red, still running or missing checks, and a missing checks source, keep the task unmerged: the merge waits
  like a busy integration branch (ADR 0051), the task is parked with `MergeWaiting` and a clear reason, no failure and no run of
  its budget is used, and it is not counted as a gate pass. With any other scope no CI status is read.
- The final pull request from the integration branch to the base branch stays merged by a person, who sees the CI of that
  pull request.

## Consequences

- A project that sets `gate.scope: ci` must make its CI run the full suite on every pull request and should require it in the
  branch protection; the pool trusts the checks it reads and runs no full suite itself except the post-merge check.
- Base results are shared per base tree and filter; two tasks with different filters on the same base each compute their own.
- The match of a changed class to its test classes is a naming and mention heuristic, not coverage data. A class it misses is
  caught by CI, which blocks the merge.

## Alternatives considered

- Make `affected` narrower (class level) for everyone: rejected, because it would change the gate of projects without CI on
  pull requests, which rely on the gate to run their tests.
- Keep waiting for another task's base run: rejected, because it was the 21-minute idle time of the issue; sharing a result per
  base tree and filter removes it.
- Merge without reading CI and leave red checks to a person: rejected, because the narrow gate is only safe when the full suite
  blocks the merge.
