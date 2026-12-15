# 0176. A test command scoped by the diff is not cached as a base and its counts are not compared

## Status

superseded by 0185

## Date

2026-12-14

## Context

Issue #619 (reported in #487). A project's test command can pick its projects from the change itself: `nx affected --base=...`,
turbo with a `...[ref]` filter, `jest --changedSince`. The gate keyed the base cache by the tree only, and stored the branch's
result as the base of the next task. After a change to a shared library (1419 tests) merged, the next task
changed one app (114 tests); its base was the cached 1419, and the gate rejected "Test count dropped from 1419 to 114".
For such a command the same tree gives different results depending on the diff.

## Decision

- The gate recognises a diff-dependent test command (`GateFactsCollector.IsDiffDependent`): `nx affected`, `--affected`, a turbo
  `...[ref]` filter, `--changedSince`, `--onlyChanged`.
- For such a command no result is read from or written to the base cache, and no head result is reused or kept as a base. The
  base is still built and tested, so a red base is still reported.
- The test counts of the base and the branch are not compared: `tests.count` gives a warning that says why, instead of a finding.
  The added and removed test names are left unknown for the same reason.

## Consequences

Good: a one-app change after a shared-library change is no longer rejected for a count drop.

Bad: a real drop of tests in the projects the branch tested is not caught for these commands; the base run costs time every
task. Comparing per project, or running the base with the branch's project list, would need the projects in the test report.

## Alternatives considered

- Key the cache by the tested project list: the list is known only after the run.
- A setting that marks the command as diff-dependent: not needed for the common tools; the detection can be extended later.
