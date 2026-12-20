# 0235. Opt-in auto-merge of pull requests that touch no risk path

## Status

accepted

## Date

2026-12-20

## Context

Issue 782, task 1147. The github publisher (ADR 0197) opens a draft pull request and stops; a person merges it later, often
in a batch. One task waited 16 hours. While it waits, other merges land and it conflicts. ADR 0197 said the publisher never
marks a pull request ready or sets auto-merge. A person (Ihor, 19 Dec 2026) approved an opt-in exception.

## Decision

This record replaces the no-auto-merge rule of [0197](0197-the-github-publisher-pushes-the-task-branch-and-opens-one-pull-request-per-task-with-gh.md).
The rest of 0197 stands.

- `publisher.autoMerge` (bool, default `false`) and `publisher.leakPatterns` (list of regular expressions, default empty) in
  `autopilot.json`. Only the `github` publisher reads them. With `autoMerge` off the publisher runs exactly the commands it ran
  before: no `gh pr ready`, no `gh pr merge`, and no extra `git log`.
- With it on, after the gate passed and the pull request is opened or updated, code (no model) decides. Auto-merge is on only
  when all hold:
  1. no changed path (new or old path of a rename) matches `riskPaths`;
  2. `AssertionApprovalStore` has no pending hold for the task (ADR 0203);
  3. no leak pattern matches the diff, the pull request body or a commit message of the branch.
- Then the publisher runs `gh pr ready <url>` and `gh pr merge <url> --auto --squash --delete-branch`. It never merges
  directly: GitHub merges the pull request when the checks the repository requires have passed, and a pull request whose
  check fails stays open. A repository with no required checks or with auto-merge switched off makes `gh pr merge --auto` fail;
  the publisher then reports "not auto-merged" with gh's first line and the pull request stays as it is (it may be ready).
- Otherwise the pull request stays as today (a draft when `draft` is true). The reason names the risk paths, says that held
  assertion changes wait, or names the leak pattern and the place it matched (diff, body, commit messages). The matched
  text is never printed, so a secret is not echoed.
- The decision `{ on, reason }` is part of `PublishResult`, is stored per task (`auto-merge.json` in the project folder of the
  workspace) and is shown on the Pool page (`autoMerge` in the pool status) and on the task (`autoMerge` in the task card).
- The task is closed when the pull request is merged, by the path that already exists for a merged pull request
  (`MergedTaskCloser`, ADR 0121 and 0148); nothing new closes it.

## Consequences

Good: a green change with no risk waits minutes, not hours, so it does not conflict. The reason is always visible. Off by
default, so no project changes without a person turning it on.
Bad: with it on, a change merges without a human read; the safeguards are the risk paths, the leak patterns and the
repository's required checks, so a project must set them. The stored decision is a file, not a column of `runs`.

## Alternatives considered

- The publisher waits for green checks itself and merges: rejected, GitHub auto-merge already waits and needs no polling.
- A column in `runs` for the decision: rejected for this change, it needs a workspace migration for one text.
