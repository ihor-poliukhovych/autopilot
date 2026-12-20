# 0251. A published task with a red pull request is sent back in its own branch

## Status

accepted

## Date

2026-12-20

## Context

A published task's pull request failed CI on GitHub for two reasons the local gate did not see (a Windows-only test ran on
Linux, a file went over the line limit). The task went back to the pool, the pull request then conflicted, and the hot-file
path of ADR 0241 merged main and pushed the same failing code. Nothing in the pool read the CI result of a published pull
request, so the task would have waited until a person closed it (issue #836).

## Decision

- The look of `PoolConflictRequeue` (the pool's `ConflictCheck` hook and the intake's `IntakeConflictCheck`) reads, with the
  same `gh pr list` call, the head commit and the checks of each published task's open pull request (`headRefOid`,
  `statusCheckRollup`), as well as whether it conflicts.
- A pull request counts as red when its checks include one that finished as `FAILURE`, `TIMED_OUT`, `STARTUP_FAILURE` or
  `ERROR`. Pending, skipped, cancelled, green or missing checks do not send a task back. The list from `gh pr list` does not say
  which checks are required by branch protection, so every failed check counts.
- A red pull request puts the task back in the pool once per head commit (the head is stored in the task's run folder,
  `ci-sent-back-head.txt`). The task gets a comment and a request in `ci-rework.json` naming the failed checks and the failing
  tests with the first lines of their messages, read from `gh run view --log-failed` of the check's workflow run. A `TaskSignal`
  of kind `ci-failure` is written to the pool events.
- The next run of the task reads the request, takes the pull request's own branch (fetched, and the local branch moved forward
  to it when behind) and runs as a rework on it with the note as the instruction (the path of the hidden `--rework-file`). The
  publisher pushes the same branch forward, so the same pull request is updated and no second one is opened (ADR 0230).
- A merge of main into a red branch is not a fix. When the pull request also conflicts, `PublishedBranchUpdater` merges and
  pushes as before (ADR 0241), and the red result of the last CI run still sends the task back with its failures. When the
  conflict could not be merged in place and the task is rebuilt on a new branch, the failures are added as a comment only.
- A pull request from a fork, or with more than one open pull request for the task, is left to the conflict rules only.

## Consequences

Good: a red pull request is fixed by an agent in the same branch without a person closing anything, and a red commit does not
loop.

Bad: a check that is not required also sends a task back; a failing test is named only when the log has `dotnet test`'s
`Failed <name>` lines, otherwise only the failed check is named.

## Alternatives considered

- `gh pr checks --required` per pull request: rejected for now, it is one call per task; the one list call is enough to find red.
- Queue the task as a normal rebuild: rejected, it opens a second pull request and does not tell the agent the failures.
