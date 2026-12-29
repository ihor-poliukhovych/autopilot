# 0314. An unreadable attempt file is told to a person and holds only its task

## Status

accepted

## Date

2026-12-29

## Context

ADR 0310 stores an unfinished conflict update in `conflict-updates/<number>.json`. A file that can never be read left its
task waiting for good: each look wrote one log line, nobody was told, and a red CI of the same pull request was not sent
back either. A write error on the file ended the whole look, and a refused removal of the temporary worktree after a
successful push was reported as a failed update.

## Decision

- An attempt file that cannot be read (an I/O or permission error) holds only its task for the conflict update. The look goes
  on with the other tasks, and a red CI of that task's pull request is still sent back.
- The looks in a row that could not read the file are counted in a small file `<number>.json.unreadable` next to it, never in
  the workspace database. A readable look removes it. At the third look (`UnreadableLooksBeforeSignal`) one TaskSignal pool
  event names the file and says a person must fix or remove it; it is not written again on later looks.
- A write error of the attempt file (`SetAttempt`, `ClearAttempt`) holds only its task: an update that cannot be counted is not
  started, and the look returns the tasks it put back.
- A removal of the temporary worktree that fails after the push (also with `UnauthorizedAccessException`) does not change the
  result: the update succeeded and no "could not be updated" comment is written. The claim check and the auto-merge switch-off
  stay directly before the push.

## Consequences

Good: a broken file reaches the Inbox once, and one task never stops the others. Bad: the count is a second file that can
itself fail to be written; the count is then 1 at every look and no signal is written.

## Alternatives considered

- A column or a table for the count: rejected by ADR 0310.

## Relation to other records

Amends ADR 0310.
