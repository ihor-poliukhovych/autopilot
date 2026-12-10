# 0148. Task close records the merged pull request, and a closed task never waits

## Status

accepted

## Date

2026-12-10

## Context

A task whose work was done outside the pool and merged by a pull request titled `#<number> ` was closed with `autopilot task close`,
which records no merge. The Pipeline card then read "Closed without merge" and drew hollow "waiting" steps, although the work was in
the base branch (issue #439). The list also drew steps the project does not run, such as Verify.

## Decision

- `autopilot task close <number>` looks for a merged pull request titled `#<number> ` into the base branch, with the same rule as
  `task close-merged` (ADR 0121: no open one with that title). When it finds one, it records the merge the way `MergedTaskCloser`
  does (the `released` history line and event with `MergedPullRequest`) and closes with the reason `released`. The UI action
  Close task runs the same helper (`MergedTaskCloser.CloseWithMergeAsync`).
- `--pr <url>` records that pull request without a lookup. It must be an absolute http or https address; it is the person's own
  statement and is not checked against GitHub.
- No proof, or a failed lookup (no `gh`, no remote, an error), never blocks the close: the task closes as before. The CLI prints
  one line saying the lookup was skipped.
- The card reads the stored `released` event: a closed task with one is merged (every visible step done, status `Done · merged`).
  A run that started after the event cancels it.
- A closed task with no provable merge says `Closed` (worked on), `Finished outside Autopilot` (never worked on) or
  `Group, all tasks closed`. Its steps that did not run are `skipped`, never `pending`, so nothing on it says "waiting".
- The list draws only `card.visibleSteps`.

## Consequences

Good: a task merged outside the pool shows as merged; closed rows say how they ended; the list matches the detail stepper.

Bad: closing a task can post to GitHub (the released write-back, when `intake.github.closeOnMerge` is on) when a merged pull request is
found, as `close-merged` does. Closing now makes one `gh pr list` call when the remote is GitHub.

## Alternatives considered

A new event or field for a manual merge: the `released` event already carries the pull request and also repairs tasks closed earlier.

Checking `--pr` against GitHub: it needs a network call and would block closing when offline.
