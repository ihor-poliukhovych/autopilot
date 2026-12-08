# 0124. The integration branch is pushed after each task merge, and a moved remote copy is never overwritten

## Status

accepted

## Date

2026-12-08

## Context

The pool merged every finished task into the local integration branch but pushed the branch only when it created it
(result ignored) and in `pool integration pr`. In between, the local branch and `<remote>/<integration>` drifted apart
with nothing saying so: one project had 59 commits only locally and 32 only on the remote (task PRs merged into the
branch on GitHub). A final merge made from the remote copy then left out 20 tasks that existed only locally, and they
were closed by hand as released (issue 324).

## Decision

- Inside the merge lock, before a task is merged, the pool fetches `<remote>/<integration>`. The remote is the configured
  `remote` when it exists, else `origin`, else the first one; with no remote nothing changes.
- After the merge has passed its check and the branch has moved, the pool pushes it with a plain push (no `--force`, no
  `--force-with-lease`): git itself refuses anything but a fast-forward.
- The pool never pushes, merges or resets when the remote copy has commits the local branch lacks (it moved, or the two
  diverged). The task is still merged locally; the merge result carries a warning that names the remote commits, and the
  person merges the remote commits in by hand. Merging them in automatically was not chosen (see below).
- A failed push (rejected, offline, no permission) or a failed fetch does not undo the merge. It is added to the merge
  message (so it appears in pool output and the run timeline) and to `IntegrationResult.RemoteWarning`. The next merge
  pushes the whole branch again, so nothing needs a retry queue.
- The comparison local against remote (ahead, behind, the tasks whose merge commit the remote lacks) is shown by the start
  of a pool run (after a fetch), `pool integration`, the Pool page and `autopilot doctor`. Doctor is OK when they are
  equal, WARN when the branch is ahead or not pushed or the remote is ahead, FAIL when they diverged. Doctor and the Pool
  page read the refs as last fetched.
- With integration off, or a repository without a remote, behaviour is as before.

## Consequences

Good: the remote copy follows the pool's work after each merge, so a person who takes another path sees everything; a
commit someone pushed to the branch is noticed and never overwritten; a rejected push is visible.

Bad: one fetch and one push per task merge. A diverged branch stays diverged until a person merges, and its tasks keep
being merged locally in the meantime. Not done here: refusing `task close` of a gate-passed task that is not yet in the
base branch, and listing tasks that are in the integration branch but not in the base.

## Alternatives considered

- Merge the remote commits into the local branch automatically before the task merge (the issue's first suggestion): it
  needs its own build and test run and conflict handling inside the merge lock, and a wrong automatic merge on a shared
  branch is worse than a warning. Left to a person for now.
- Fast-forward the local branch to the remote when it only lags: safe, but the pool would then build on commits it has not
  checked; the warning is the same either way.
- Force-push, or `--force-with-lease`, to win a divergence: never for a branch other people push to.
- Push only at `pool integration pr`: the cause of the drift.
