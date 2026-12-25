# 0269. An unknown or foreign pull request head means a person's commits

## Status

accepted

## Date

2026-12-25

## Context

ADR 0227 puts a published task back in the pool when its pull request conflicts with main, and ADR 0241 first tries to
update the branch in place. When that fails the task is rebuilt from slice 1 on a local branch of the same name. In 1.1.73 a
reviewed pull request with several fix commits made by a person was rebuilt that way while the fixes went on in the same
branch (issue #949). The step could not tell the pool's commits from a person's, and it dropped the reason the update in
place failed.

## Decision

- A numbered workspace migration (046, ADR 0201) makes `pool_pushed_heads`: per project, task and branch, every commit the
  pool pushed. `GitHubPublisher` records the commit it pushes for a task branch, and `PublishedBranchUpdater` records the
  commit it pushes after a successful update in place (`PushedHeadStore`).
- `PoolConflictRequeue` compares the head of the task's one open pull request with that record. A head that is not recorded,
  or a task with nothing recorded (a pull request from before this change), counts as a person's commits. The same holds for
  a fork or for more than one open pull request. The step then does not call the updater, does not add the task to the pool
  and writes nothing to GitHub. It writes one `PrConflict` task signal per main head for the Inbox: the pull request conflicts
  with the base branch and was not updated because the branch has commits the pool did not push.
- A head the pool recorded behaves as in ADR 0227 and 0241: update in place first, then the rebuild fallback. The red-CI
  send-back of ADR 0251 is unchanged. When the update in place fails, its `Detail` is written to the task as a comment before
  the rebuild.
- A person's `pool remove` (CLI or UI) is stored in `pool_person_removals`. The conflict look puts nothing back for that task
  until a person adds it again with `pool add`.
- ADR 0227 and 0241 are not edited; this record narrows when their rebuild is allowed.

## Consequences

Good: a pull request with a person's commits is never replaced or doubled, and the step is exact when it knows and safe when it
does not.

Bad: pull requests published before this change are left alone on their first conflict until a person updates them or pushes
through the pool again; a branch the pool pushed but whose later pool push failed to record is also treated as a person's.

## Alternatives considered

- Guess from the git history (author, commit message): rejected, it is not exact and fails on squashed or amended commits.
- Treat a missing record as the pool's: rejected, it would still rebuild older pull requests that hold a person's commits.
