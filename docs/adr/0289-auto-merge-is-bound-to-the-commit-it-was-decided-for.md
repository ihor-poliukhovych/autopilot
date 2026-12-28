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
  refuses because the head moved ("Head branch was modified"), the decision is "not on" and its reason names the judged
  commit. Another failure that only mentions a head is reported as it is.
- The judged commit is stored with the task decision (`AutoMergeDecision.JudgedCommit`, in `auto-merge.json` of the project
  folder), so it survives a restart. No migration is needed.
- The pool reads `autoMergeRequest` in its pull request listing. `PoolAutoMergeGuard` looks at the tasks that are open and
  whose stored decision is on. It acts only on pull requests of the own repository that belong to the task: an address a run of
  the task published, or a branch of the task. A title never makes a pull request the task's, and a fork is never touched.
- A pull request with auto-merge on whose head is not the judged commit gets `gh pr merge --disable-auto`, the task signal
  `auto-merge-head-moved` and a comment with both commits. A head that is still the judged commit is left alone.
- The decision is stored as off only when no pull request of the task is left with auto-merge on. Until then the task is
  looked at again.
- A failed switch-off keeps the decision on and stores it as failed, with the reason. It writes the signal
  `auto-merge-still-on` and a comment once per pull request and head commit, and the next look tries again. The Inbox shows that
  signal although a published task is no longer in the pool, without the 24 hour window of the other signals, until the
  decision no longer says failed. The auto-merge row of the Pool page says "still on" with the reason.
- A decision stored before this record is on and names no judged commit. It is unknown, so auto-merge is switched off and a
  person is told. Only naming it was rejected: GitHub could merge a commit nobody decided on before the person reads the note,
  while switching off costs one manual merge or one more publish.
- The guard reads the decisions before the listing and again right before each switch-off. A decision that changed since then
  was made by a publish: it is neither acted on nor overwritten.
- It runs at the conflict check of a pool run, before the requeue of conflicting pull requests (which can take long or fail)
  and again after it (which can push to a published branch), and at the end of the `github-intake` run.

## What is still not covered

- A push that GitHub merges before the next look. A pool run looks at its conflict check interval (10 minutes by default)
  while it waits for its tasks; without a pool run only the intake run looks. When the required checks of the new head pass
  first, GitHub merges under the old decision.
- No look at all: no pool run is alive and the GitHub intake is off or fails before its end; the project keeps its tasks in a
  tracker; the remote is not on github.com; the task is closed although its pull request is open.
- A listing that fails, and a pull request older than the newest 300 into the base branch.
- The pool's own update of a published branch (ADR 0241) pushes without switching auto-merge off first; the look after the
  requeue does it.
- Auto-merge that a person set on a pull request whose stored decision is off is left alone.
- A publish that ends between the second read of the decision and the switch-off has its auto-merge switched off. The stored
  decision is the new one and says on, while GitHub waits for a person.

A repository setting closes the gap of a late push: branch protection or a ruleset on the base branch with "Dismiss stale pull
request approvals when new commits are pushed" together with "Require approval of the most recent reviewable push" makes a new
commit need a fresh approval, so auto-merge waits for a person. Autopilot does not set it. Without a required approval, no
repository setting binds auto-merge to a commit.

## Consequences

- With a pool run or the intake alive, the window of an unjudged merge is the time between a push and the next look.
- Each conflict check makes up to two more `gh pr list` calls when some decision is on.
- The intake run now writes to GitHub in one case: it switches auto-merge off (ADR 0227 made it read only).

## Alternatives considered

- Only `--match-head-commit`, no later look: rejected, the flag guards the moment of enabling only.
- Do not use GitHub auto-merge and let the pool merge with `--match-head-commit` after the checks: it binds the merge itself,
  but changes ADR 0235 (GitHub merges, the publisher never does) and needs a pool run alive for every merge.
- Autopilot sets the branch protection that asks for a fresh approval: rejected, it is the owner's repository setting, needs
  administration rights and makes every auto-merge wait for an approval.
- A required status check that compares the head with the judged commit: the judged commit lives in the local workspace, so
  it would need a write to GitHub and a workflow in every repository.
- For a stored decision without a judged commit, only tell the person: rejected above, the unjudged commit could be merged
  before the person reads it.
