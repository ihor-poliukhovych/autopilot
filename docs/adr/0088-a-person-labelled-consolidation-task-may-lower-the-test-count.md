# 0088. A task labelled consolidation by a person may lower the test count

## Status

accepted

## Date

2026-12-07

## Context

The gate rejects a change with fewer tests than the base (`tests.count`). That is right for most tasks, but a task that
merges duplicate tests must lower the count, and no such task could ever pass (task 658). A person decided on a label
and a rule (option A).

## Decision

- Only a person sets the label `consolidation` on a task. The gate reads it from `Evidence.Labels` (the task's labels,
  copied from the work item); the match ignores letter case. Agents do not set it and nothing in the pipeline adds it.
- With the label, a lower test count is not a finding. `MergeGate` adds a warning `tests.count` to
  `GateDecision.Warnings` instead. Any drop is allowed; there is no limit on how many tests may go.
- The warning names every test that ran on the base and not on the branch, by its full name, with none cut off at the
  usual 10-name limit of other messages.
- The names are read from the same report files that are counted (TRX, and JUnit XML), for the base and for the
  branch, also when the base result comes from the cache (the cache entry keeps the names; its key is now
  `gate-base/v3`, so an older entry without names is never reused). If the names of either side cannot be read (for
  example a Jest or Vitest report), the drop stays a finding even with the label.
- The label affects only the test count rule. `tests.pass`, `tests.build`, `tests.skips`, `tests.cut-off`,
  `tests.deleted` and every other rule give the same result as without it.
- The warning is shown as other gate warnings are: in the gate log, in `gate.json` and in `PULL_REQUEST.md`.

## Consequences

Good: duplicate tests can be merged, and a person sees exactly which tests went.

Bad: the label is a trust decision. Nothing in code stops an agent that may edit task labels from setting it, so the
label is only as safe as the people who set it. Deleting a test file still stops at `tests.deleted`, so a
consolidation must move or empty tests inside files that stay. A theory's cases count as one name, so a drop that
removes only cases of a theory lists no name; the warning says so.

## Alternatives considered

- Allow a drop up to a number set in the config: it needs no person but also lets an agent delete tests quietly.
- Let the reviewer decide: the reviewer is an agent and the rule is about trust in the test suite.
