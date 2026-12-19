# 0227. A published task whose pull request conflicts with main is put back in the pool

## Status

accepted

## Date

2026-12-18

## Context

When main moves on and the open pull request of a published pool task starts to conflict with it, nothing happened: the
task is done for the pool, the pull request stays CONFLICTING and its issue stays open (issue #764). After a run that
merged several pull requests in a row, seven of them sat in conflict for most of a day until a person put the tasks back
by hand. ADR 0197 allows the github publisher only push, create and edit; closing or commenting on a pull request would
be a new kind of GitHub write. The pool master decided to add none.

## Decision

- The GitHub intake schedule run (`IntakeConflictCheck`) runs the same check once per run, with a synthetic run id for the
  signal event and the current head of the remote base branch. A task it puts back is seen by the auto-start of ADR 0204,
  which starts a pool run when none is alive, so the case of a finished pool run is covered.
- While a pool run is alive (every ten minutes, `PoolRunOptions.ConflictCheck`), `PoolConflictRequeue` lists the pull
  requests with one read-only `gh pr list --json ...,mergeable` call and looks at the open ones of published tasks (last
  run passed the gate; the task is not queued, running or parked).
- A task whose open pull request or requests are all `CONFLICTING` goes back in the pool for a rebuild on the current
  main. `MERGEABLE`, `UNKNOWN` and a missing state leave it alone; so does a task with one clean open pull request.
- The put-back is stored with the main head it was made for, in the table `pool_conflict_requeues` (migration
  `045-pool-conflict-requeues.sql`, ADR 0201). A task is put back once per main head.
- A task signal of the kind `pr-conflict` is written. The Inbox shows one signal line for the task, naming the
  conflicting pull request, while the task waits in the pool; it goes when the task runs again or is done.
- **Closing the old pull request is left out on purpose.** No comment, close or other write to GitHub is added: the only
  write is the usual publish of the rebuilt task's new pull request. A close with a link to the new pull request can be
  added later by its own record.

## Consequences

Good: tasks stuck behind a moved main are rebuilt without a person. Reading pull requests costs one `gh` call per look.

Bad: the old pull request stays open next to the new one until a person closes it. The check on the intake schedule run
is only as frequent as that schedule.

## Alternatives considered

- Close the old pull request with a link to the new one: a new GitHub write, so it needs a person's approval (ADR 0197).
- Comment on the old pull request only: the same.
