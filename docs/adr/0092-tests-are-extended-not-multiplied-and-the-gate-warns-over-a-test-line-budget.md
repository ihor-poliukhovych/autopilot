# 0092. Tests are extended, not multiplied, and the gate warns over a test-line budget

## Status

accepted

## Date

2026-12-08

## Context

Agents add tests with every change, and nothing pushes them to reuse the tests that are already there. The same rule
gets checked again in a new test at every layer, and some tests only search the text of a CSS or JavaScript file. Each
such test costs time in every later build, review and gate run, and breaks on edits that change no behaviour.

The gate's `evidence.test-change` rule (`gate.requireTestChange`) asks for an added test line whenever a file outside
the tests changes. For a change to styles or documents there is often no behaviour to test, so the rule asks for a
test that proves nothing.

The gate must still reject a code change that comes without a test.

## Decision

- The red-test, implementer and reviewer prompts tell the agent to:
  - extend existing tests instead of adding new ones next to them;
  - test each rule once, at the lowest layer that can check it;
  - not assert on the source text of CSS or JavaScript files.
- A new setting `gate.maxTestLinesAdded` (default 400) is a budget for the test lines one change adds. A change that
  goes over it gets the warning `tests.budget` and nothing more: the budget never rejects a change.
- `evidence.test-change` is not required for:
  - a CSS-only change: every non-test file is `*.css`;
  - a doc-only change: every non-test file is `*.md` or is under `docs/`.

## Consequences

Good: the test suite grows with the rules it checks, not with the number of changes. A person who reviews a change
sees when it adds unusually many test lines. A style or document change needs no test written only to satisfy the
gate.

Bad: the prompt rules are advice to a model; code does not enforce them. A warning can be ignored, and a count of
lines cannot tell a useful long test from a repeated one. A style change that breaks a page passes the gate without a
new test. The two exceptions are separate, so a change whose non-test files are partly CSS and partly documents
outside `docs/` still needs a test line.

## Alternatives considered

- Reject a change over the budget: some changes need many test lines, and a rejection would push the agent to drop
  useful tests or to pack them into fewer lines.
- Prompt rules only, with no budget: nothing would show a person that a change added far more tests than usual.
- Drop `evidence.test-change`: code changes would again pass without any test.
- Keep `evidence.test-change` for CSS and document changes: it leads to tests that assert on source text, which the
  prompts now forbid.
