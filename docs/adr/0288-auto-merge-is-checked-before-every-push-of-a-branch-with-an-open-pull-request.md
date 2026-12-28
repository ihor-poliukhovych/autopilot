# 0288. Auto-merge is checked before every push of a branch with an open pull request

## Status

accepted

## Date

2026-12-28

## Context

Task 1266 switched auto-merge off before a push, but only with `publisher.autoMerge` on (ADR 0235 says that with the setting
off the publisher runs exactly the commands it ran before). A pull request can still have auto-merge on while the setting is
off, for example when the setting was turned off after a publish or a person set it by hand. New commits pushed to such a
branch would then be merged by GitHub without the decision a later publish makes. Task 1275, owner decision of 2026-12-28.

## Decision

This record supersedes the part of [0235](0235-opt-in-auto-merge-of-pull-requests-without-risk-paths.md) that says that with
`publisher.autoMerge` off no extra command runs.

- Before every push of a task branch (publish and publish of a stored draft), the github publisher looks up the open pull
  requests of the branch with `gh pr list --head`, whatever `publisher.autoMerge` says.
- Every open pull request of the branch with auto-merge on is switched off with `gh pr merge --disable-auto`, all of them,
  before the push.
- Pull requests from forks (`isCrossRepository`) with the same branch name are ignored in every lookup.
- Only an explicit JSON null `autoMergeRequest` means auto-merge is off. A failed or timed-out lookup, an empty or unreadable
  answer, a missing or unexpected `autoMergeRequest`, or a number that is not a number stops the publish before the push, and
  the publish result says why.
- With the setting off, auto-merge is not switched on again after the push. With it on, the decision after the push is as in
  ADR 0235.

## Consequences

Good: new commits never reach a branch that GitHub would merge on its own. Bad: with the setting off, a publish now needs
`gh` to answer before the push, and one more `gh pr list` call is made.

## Alternatives considered

- Look up only with the setting on (ADR 0235 as it was): rejected by the owner, the state on GitHub does not follow the setting.
