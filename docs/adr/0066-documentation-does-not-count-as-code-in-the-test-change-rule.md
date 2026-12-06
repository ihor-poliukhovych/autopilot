# 0066. Documentation does not count as code in the test-change rule

## Status

accepted

## Date

2026-12-06

## Context

Task 685 was a docs-only audit. Its branch changed only `docs/AUDIT-BASE-BRANCH-INPUTS.md`, the reviewer approved it,
and the gate still rejected it with `evidence.test-change`: "Code outside tests changed but no line was added to a
test file." The rule counted every file that is not a test as source, so a task that changes only documentation could
never pass while `gate.requireTestChange` is on, and the next attempt might add a test that proves nothing.

## Decision

`gate.docPaths` is a list of glob patterns that mark documentation, default `docs/**`, `**/*.md`, `*.md`. For
`evidence.test-change`, a change counts as code only when a changed file is neither a test (`gate.testPaths`) nor
documentation. A change of code and documentation still needs a test line. Nothing else changes: size limits, `paths.*`
rules and the ADR and knowledge-base protections still see documentation files. `ConfigLoader` refuses an empty entry.

## Consequences

Good: a docs-only task can pass the gate; no test is added only to satisfy the rule.

Bad: a Markdown file that is really code (a prompt template the program reads) no longer asks for a test line; a
project lists such files outside `gate.docPaths` or narrows the list.

## Alternatives considered

- Switch `gate.requireTestChange` off for docs-only tasks by hand: rejected, it is a per-task exception that a person
  must remember.
- Reuse `context` paths: rejected, they are protected rule files that no agent may change, not documentation.
