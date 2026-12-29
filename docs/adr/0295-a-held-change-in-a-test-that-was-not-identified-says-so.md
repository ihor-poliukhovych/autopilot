# 0295. A held change in a test that was not identified says so

## Status

accepted

## Date

2026-12-28

## Context

ADR 0285 holds a changed or removed assertion whose test cannot be identified, and binds its approval to that one state of
the file. The person saw only the file and the line. They could not tell which test it was or why the same question came
back after the base branch changed the file, and the Inbox joined removals from different such tests under one heading
(issue 1030).

## Decision

This adds to ADR 0285. What is held and what an approval covers do not change.

- The park reason, the command output, the task comment and the Inbox card say that the test was not identified and that
  the approval covers only this state of the file. "This test method no longer exists" is said for such a test too.
- When the same line of the same file was approved for the task only in other states of the file, the question also says
  that the file changed since the approval. The hold stores this as one mark for the text. The stored approval leaves it
  out, so it never decides what is covered. The text does not say who changed the file.
- The Inbox joins two tasks under "changed the same check" only when their marks of an unidentified test are equal too,
  that is, when the file was and became the same in both, and when both or neither are asked again because the file
  changed: one list is shown for the whole group.

## Consequences

Good: a person sees what they approve and why they are asked again.

Bad: two tasks that remove the same line of the same unidentified test, with other differences in that file or with an
earlier approval in only one of them, are now shown as two cards. The record does not tell which of two tests with the same title lost the line.

## Alternatives considered

- Say in general that the file may have changed: the person could not tell a repeated question from a first one.
- Store the earlier state or the commit to name what changed the file: more stored data for one sentence.
- Name the test by its line number: a number moves with every edit, so it would not identify the test either.
