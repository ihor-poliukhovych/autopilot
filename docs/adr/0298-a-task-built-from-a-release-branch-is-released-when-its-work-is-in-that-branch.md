# 0298. A task built from a release branch is released when its work is in that branch

## Status

accepted

## Date

2026-12-28

## Context

ADR 0110 says a task is released when its work is in the base branch. A project can list `releases.items`, each with its
own branch, and `pool run --release <name>` builds a task from that branch. The released check looked only at the base
branch, so a task whose pull request was merged into its release branch stayed open, and `sync.writeBack.states.done` with
`doneOn: "released"` did not move the tracker item until the release reached the base, which can be weeks later
(issue 999). The person who owns the project decided that the work being in the release branch is enough.

## Decision

This refines ADR 0110. ADR 0110 is not edited.

- For a task with a release (a `release:<name>` label) whose release has a branch other than the base, `released` means
  its work is in that release branch. The check also accepts the base branch, so a release task whose work reached the
  base first is still found.
- The `released` event names the branch the work was found in in `baseBranch`, and the history line says
  "Released in <branch>".
- A task without a release keeps today's meaning: only the base branch, and the event names it.
- The event is written once. The task is closed by it, so a later merge of the release branch into the base finds
  nothing new and writes nothing to the tracker.
- The released check fetches the base branch and the branches of the releases that open tasks were built from, and no
  other release branch. `task close-merged`, the pool's release check and the web button use the same lookup
  (`MergedTaskCloser.ReleaseBranchLookup`), so every path gives the same answer.

## Consequences

- A task of a release is done in the tracker when its pull request reaches the release branch, not when the release ships.
- Merged pull requests are still looked up against the base branch only.

## Alternatives considered

- Keep looking at the base branch only: the tracker item then waits for the release to ship, which can be weeks after the work was merged.
- Write a second event when the release reaches the base branch: the tracker item would be changed twice for the same work.
- Fetch the branches of all releases: more calls to the remote, also for releases that no open task was built from.
