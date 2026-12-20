# 0249. Red tests are protected per method, and an unchanged green-test fix round that names a red file is a question

## Status

accepted

## Date

2026-12-20

## Context

The red-test step often adds one test to an existing test file. The guard protected the whole file, so the implementer could not
update older tests in it that the planned change makes obsolete (issue #834). The green test failed twice on those older tests,
the implementer said so in its `doubts` and changed nothing, and the pool retried the task as an ordinary failure.

## Decision

1. `RedTestGuard` protects the test methods the red-test step added, not the whole file. A method that was in the file at the base
   commit is not red: it follows the existing-test rules (`CheckExisting`, ADR 0203): removal gives `existingtest.removed`, a
   changed assertion gives `existingtest.loosened`, which the gate holds for approval. An added method that is removed, skipped or
   whose assertion changes still gives `redtest.removed`, `redtest.skipped` or `redtest.loosened`. A red file with no base version,
   or one where the red step added no method, is protected whole as before. The implementer prompt of the green step says so.
2. When a green-test fix round changes nothing and the implementer's `doubts` name a red test file, the step's rejected result
   carries a `QuestionReason` naming the failing check and the implementer's reason. The pool parks the task with
   `ParkCode.CannotFix` and starts no new attempt. Without a red file named, the step ends as `greentest.failed`, as before.

## Consequences

Good: older tests can follow the new design without a person editing them; a block no retry can solve goes to a person at once.

Bad: methods are found by a line-based reading of the test file (marker line and signature), so a renamed older test counts as
removed.

## Alternatives considered

Lifting the file restriction only in the prompt: the guard would still reject the change. Retrying with more rounds: the outcome
cannot change.
