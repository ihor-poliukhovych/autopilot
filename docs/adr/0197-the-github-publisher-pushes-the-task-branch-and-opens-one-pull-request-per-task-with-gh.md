# 0197. The github publisher pushes the task branch and opens one pull request per task with gh

## Status

accepted (the no-auto-merge rule is replaced by [0235](0235-opt-in-auto-merge-of-pull-requests-without-risk-paths.md))

## Date

2026-12-16

## Context

On a GitHub project a task run that passes the gate left its result local: the branch `autopilot/<n>` and a `PULL_REQUEST.md`
bundle. `modules.publisher` knew only `local` and `azure-devops`, so a person had to push and open the pull request by hand
and copy the text over. `autopilot pool integration pr` already opens one combined draft pull request with `gh`, which fits
pool runs but not a single task run, where a reviewer wants one pull request per task (issue 668).

## Decision

- `modules.publisher.type` accepts `github`. After the gate passes, the local bundle is written first (as with Azure DevOps),
  then the task branch is pushed to the project's remote and a pull request into the base branch is opened.
- Everything goes through the process runner with the arguments as a list: `git` for the push, `gh pr list`, `gh pr create`
  and `gh pr edit` for the pull request. The body goes in a temporary file (`--body-file`), because a long text does not fit on a
  Windows command line. No token is read or stored; the person's `gh` and git sign-in is used.
- The title is the commit subject Autopilot already built from the title template (else the task title). The body is the text of
  `PULL_REQUEST.md` without its title line and without the pointer to the local patch, cut at 60000 characters. A task from a
  GitHub issue (external id `github:owner/name#N`, or an issue link) gets `Closes #N` first (`Closes owner/name#N` for another repository).
- `publisher.draft` decides draft or normal, as for Azure DevOps. The commit and title templates apply through the request.
- The push is never forced and runs no hooks. When the remote already has the branch with commits the local branch lacks, the
  local branch is renamed to `-attempt-N`, as the Azure DevOps pusher does. When the remote branch is an ancestor, it is pushed forward.
- When the branch already has an open pull request, its title and body are updated; no second one is opened. Its draft state is not touched.
- It never marks ready, approves, merges or sets auto-merge.
- A push or `gh` failure returns an error that names the step (and says the branch was pushed when it was); the local draft stays
  and the task is not lost. `--no-publish` and `--source local` keep the draft local as before.
- `autopilot doctor` checks, when the publisher is `github`, that the remote is a GitHub repository and that `gh auth status` succeeds.

## Consequences

Good: a finished task shows up as a pull request on GitHub, like on Azure DevOps, with no copying and no stored secret.

Bad: it needs `gh` installed and signed in, and git able to push (`gh auth setup-git`). A pull request edited by a person has its
title and body replaced on a re-run of the same task.

## Alternatives considered

- The GitHub REST API with a token: needs a secret stored by Autopilot, which the intake already avoids.
- Reusing `pool integration pr`: opens one combined pull request, not one per task.
- Leaving an existing pull request alone on a re-run: the text would go stale after a new attempt.
