# 0230. A task has at most one open pull request on GitHub

## Status

accepted

## Date

2026-12-19

## Context

ADR 0197 opens one pull request per task branch. When a task is rejected or its branch conflicts, the pipeline starts a
`-attempt-N` branch and the publisher opens a new pull request, while the old one stays open. In one week tasks had two or
three open pull requests each, and a person closed the old ones by hand (issue 781).

## Decision

- When the github publisher opens a new pull request (the `gh pr create` path), it then lists the open pull requests of the
  repository and closes every other one whose head is a branch of the same task: `<prefix><id>` or `<prefix><id>-attempt-N`.
  It uses `gh pr close <n> --comment` and the comment contains the address of the new pull request.
- Another task is never touched: the match is exact (`autopilot/11460` is not a branch of task 1146).
- Nothing is closed when the publisher updates the existing pull request of the same branch (`gh pr edit`).
- A failed close does not undo the publish: the result stays successful with its location, and its message names the failed
  `gh pr close` step and says the new pull request was opened. No token is read or stored.
- The rules of ADR 0197 for the branch stay: a remote branch that is an ancestor of the local one is pushed forward and its pull
  request reused; the push is never forced.
- Updating a conflicting published branch in place (merging the base into it) is not part of this record.

## Consequences

Good: a task never has two open pull requests, with no manual clean-up. Closing a pull request is a write to the project's own
repository, as opening one already is.

Bad: a person who deliberately kept an older attempt open for comparison finds it closed (it can be reopened).

## Alternatives considered

- Only reusing the old branch: a rejected attempt needs a new branch, so a second pull request would still appear.
