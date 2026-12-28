# 0289. Auto-merge is bound to the commit it was decided for

## Status

accepted

## Date

2026-12-28

## Context

Issue 1267. The auto-merge decision of ADR 0235 is made for one commit: the head the publisher pushed. The call that turned
auto-merge on did not name that commit, so a later push to the branch (by the pool or by anyone with push rights) was merged
under the first decision. The integration merge already passes `--match-head-commit`.

The flag alone does not close this. With `--auto`, the expected head is an input of the call that enables auto-merge, and
GitHub's `AutoMergeRequest` object has no field for a commit. So it guards only the moment of enabling, not a push that comes
later. This follows from the GraphQL schema; it was not tried on a real pull request.

## Decision

- `GitHubPublisher` passes `--match-head-commit <sha>` to `gh pr merge --auto`, where `<sha>` is the head it pushed. When gh
  refuses because the head moved, the decision is "not on" and its reason names the judged commit.
- The judged commit is stored with the task decision (`AutoMergeDecision.JudgedCommit`, in `auto-merge.json` of the project
  folder), so it survives a restart. No migration is needed.
- The pool reads `autoMergeRequest` in its pull request listing. At each conflict check, for every open pull request of a
  task whose decision is on and whose auto-merge is on at GitHub, a head other than the judged commit makes
  `PoolAutoMergeGuard` run `gh pr merge --disable-auto`, store the decision as off, write the task signal
  `auto-merge-head-moved` and comment the task with the judged and the current head. A head that is still the judged commit
  is left alone.
- When switching off fails, the decision stays on, the signal says that auto-merge is still on and why it could not be
  switched off, and the next look tries again.

## Gap that remains

A push that GitHub merges before the pool looks again is not caught: the pool looks at its self-check interval, and when the
required checks of the new head pass first, GitHub merges the pull request under the old decision.

A repository setting closes it: branch protection or a ruleset on the base branch with "Dismiss stale pull request approvals
when new commits are pushed" together with "Require approval of the most recent reviewable push" makes a new commit need a
fresh approval, so auto-merge waits for a person. Autopilot does not set it. Without a required approval, no repository
setting binds auto-merge to a commit.

## Consequences

- The window of an unjudged merge is the time between a push and the next look, not unlimited.
- The conflict check makes one more `gh pr list` call per look when some decision is on.
