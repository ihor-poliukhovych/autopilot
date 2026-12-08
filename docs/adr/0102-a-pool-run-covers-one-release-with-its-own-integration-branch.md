# 0102. A pool run covers one release, fixed at start, with its own integration branch

## Status

accepted

## Date

2026-12-07

## Context

Task 804, a follow-up to task 198. A project can define releases (`releases` in the settings), and a task belongs to one
by its `release:<name>` label or its tracker iteration. A single-task run already builds on the release's branch. The
pool did not know releases: it took every queued task and put all of them on one integration branch cut from the base
branch (ADR 0024), so release work and main work were mixed. This extends ADR 0024 and ADR 0048.

## Decision

- A pool run covers one release, fixed when the run starts: `pool run --release <name|none>`. `PoolRunOptions.Release`
  holds it and cannot change. The runner reads only queued tasks of that release (`ReleaseCatalog.ReleaseOf`) and
  leaves the others in the pool for their own run. `none` takes only tasks without a release. Started without
  `--release`, a project with releases takes the current release, or `none` when no release is current. No scope, and so
  no filter, is the only case in a project without releases. The run records its release on its start event, which the
  run status shows.
- Each release run has its own integration branch, `integration/<date>-release-<name>`, cut from the release's branch
  (not from the base branch). Task worktrees of the run branch from it, so they build on the release branch. Its final
  pull request targets the release branch. Nothing from a release run reaches the project's integration branch.
- The "no release" run keeps today's integration branch and base branch.
- The per-release branch is stored in a new table, `pool_integration_release` (project, release, branch, base branch,
  final PR and reviewed head), created on use like `pool_integration_carry_pending`. The rows of `pool_integration` and
  `pool_integration_merges` are not changed; merges of a release branch are recorded in `pool_integration_merges` under
  the release branch's name, so they never mix with the project-level branch.
- The carry of ADR 0048 does not apply to a release branch: it starts from its release branch, and tasks merged earlier
  into another integration branch are not copied into it.
- The scope is not read again while the run works: switching the release selector in the header never starts a run and
  never changes a running one.

## Consequences

Good: release work stays out of main's integration branch, each release gets its own final PR, and the model of ADR 0024
and 0048 is kept per release. A project with no releases behaves as before.

Bad: more integration branches to review, one per release run. A task whose release changes while queued waits for the run
of its new release.

## Alternatives considered

- Merge release tasks straight into the release branch: skips the integration step and its build and test check.
- Put release tasks on the project's integration branch: mixes release work into main's branch.
