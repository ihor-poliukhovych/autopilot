# 0132. Tracker copies can be named by the tracker's number

## Status

accepted

## Date

2026-12-09

## Context

The workspace keeps a copy of each tracker item as a task with its own running number (ADR 0080). The pages, the pool,
the runs and `autopilot implement` already know a tracker item by the tracker's id, but `autopilot task` and its
messages used the copy's own number, so one item had two numbers and a person had to translate between them.

## Decision

- A new setting `tasks.numbers` is `local` (default) or `tracker`. It only matters in a tracker project.
- With `tracker`, `autopilot task` commands accept the tracker's number of a copy and print it in lists. A number that
  is no tracker id of a copy is still taken as the copy's own number; when both exist the tracker id wins.
- Copies without a numeric tracker id (a note, a group row, a GitHub issue) keep their own number.
- The stored numbers do not change: runs, history, parents and branch names keep working, and the JSON of
  `autopilot task list --json` keeps `number` and carries the tracker id in `externalIds`.

## Consequences

- No migration. Turning the setting on or off changes only what is shown and accepted.
- A local number that equals some other item's tracker id is shadowed while the setting is on; the tracker id is meant.
- Also in this change: when the tracker cannot be read, the pages show the open copies the workspace last kept
  instead of failing, as long as there are any.

## Alternatives considered

- Always use the tracker's number, with no setting. Rejected: the numbers a person types and reads in `autopilot task`
  would change in every tracker project without anyone asking for it. The default stays `local`.
- Renumber the stored copies to the tracker's id. Rejected: runs, history, parents and branch names refer to the stored
  number, so it would need a migration, and tasks without a numeric tracker id could collide with the new numbers.
- Let the copy's own number win when it equals another item's tracker id. Rejected: with the setting on, a person means
  the number they see in the tracker and in the lists.
