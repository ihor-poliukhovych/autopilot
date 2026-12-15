# 0191. A test change counts only if a test fails on the base

## Status

accepted

## Date

2026-12-15

## Context

The rule `evidence.test-change` was met by one added line in any test file, even a comment. The check that a test fails
without the change (`NewTestsOnBase`, the added and changed test classes run on the base checkout) was advice only, and
`RedTestGuard` (weakened assertions in existing tests) ran only in the full pipeline, not in the default one.

## Decision

- For a change that touches source code (not tests, docs or CSS under `gate.docPaths`) and has a base run, the rule is met
  only when at least one added or changed test class fails on the base or does not build there
  (`BaseTestOutcome.FailsOnBase`, `DoesNotBuildOnBase`) and the branch passes (`tests.pass`). When every class passes on
  the base, or there is none, the change is rejected with `evidence.test-change`; the finding says that no added or
  changed test fails on the base and names the classes that pass there.
- A .NET change whose changed test files declare no test class (a comment in a helper, a data file) has an empty list and
  is rejected the same way.
- Without a base run (a stack other than .NET, or the run was not possible: a failed setup, a timeout, a crash, a run
  without results) the rule keeps the added-line check, and the gate adds a warning with the same rule id that the base
  run was not possible. Only a build that failed on the base counts as "does not build there".
- A task that carries the label `refactor`, set by a person on the task (as `consolidation`, ADR 0088), needs no failing
  test. The gate names the label in a warning. Triage never grants it: a triage verdict or note is not read.
- `RedTestGuard.CheckExisting` runs in the gate of every pipeline. A deleted, removed, skipped or loosened assertion in an
  existing test rejects the change; an edit of an existing test file that the implementer did not name in its doubts only
  warns, because ADR 0092 tells agents to extend existing test files.

## Consequences

- A comment-only test change, or a test that passes without the change, no longer proves coverage.
- A refactor must be labelled by a person; an unlabelled refactor with passing tests is rejected.
- The base run was already made for every change with test files, so the gate costs no new run.

## Alternatives considered

- Let the triage verdict grant the refactor exemption: an agent could exempt its own work from the rule that checks agents.
- Count a build failure, a timeout or a crash on the base as "fails there": a run that could not be made says nothing about the tests.
- Reject an unnamed edit of an existing test file: it would reject the extensions ADR 0092 asks for.
