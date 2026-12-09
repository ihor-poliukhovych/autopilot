# 0130. Tests that fail on the base too do not reject a change

## Status

accepted

## Date

2026-12-08

## Context

The gate rejected a change with `tests.pass` when any test failed on the branch. While the base branch had failing
tests, every task was rejected for them, and the gate's fix round sent the implementer to repair code outside its task
(task 870: the same 11 failures on both sides, then a 60 minute timeout).

## Decision

- The gate compares the names of the failed tests of the branch with those of the base. `tests.pass` is raised only for
  tests that fail on the branch and not on the base, and names them. The others are listed in the warning
  `tests.base-failing`.
- The names include the arguments of a theory case, so another failing case is a new failure.
- The base cache stores the failed names.
- When the names are not known to be complete, `tests.pass` is raised as before: an older cache entry, a report without
  names (Jest JSON), a counted failure without a result, a timed out or aborted run, or a failed test command chained
  with `&&`.
- The gate's fix round gets only the new failures and is told that the base failures are out of scope.

## Consequences

- A change can pass the gate while the base is red. A person or another task has to repair the base.
- A test that fails on both sides for a different reason on the branch is not seen; the warning names it.
- The comparison is by name only. A failing test with changing arguments in its name counts as new.
- Checks after the gate (such as the one after a merge into the integration branch) are not changed.

## Alternatives considered

- Keep rejecting on any failure: a red base then rejects every task and starts fix rounds on code outside the task.
- Compare only the number of failed tests: a change that fixes one test and breaks another would pass.
- Skip the failing tests of the base in the branch run: it needs a filter for each test runner and hides their results.
