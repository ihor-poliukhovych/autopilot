# 0326. Git calls that can fire a hook run with the child environment, and the others run no hook

## Status

accepted

## Date

2026-12-30

## Context

Build and test commands start from the allow-list of `ChildEnvironment` with a fake profile folder (ADR 0187). The git calls of
the harness did not: `git commit`, `merge`, `checkout` and `worktree add` start the hooks of the repository (husky,
lint-staged, `npm test`), and those run files the agent has just changed, with the full environment and the real profile of
the owner. A push starts `reference-transaction` even with `--no-verify`, and `core.fsmonitor` names a program that git starts
on `add` and `status`.

## Decision

- A call that can fire a hook (`GitClient.RunHookedAsync`: commit, merge, checkout, worktree add, and the commit of the ADR
  renumbering) starts from the `ChildEnvironment` allow-list plus the project's `passEnvironment`, with a fake profile
  folder (`ChildProfile`). The owner's global git settings reach it through `GIT_CONFIG_GLOBAL`: a file written from
  `git config --global --list -z` (`GlobalGitConfig`). Entries that carry a credential (extra headers, credential helpers,
  a user name or token in a URL, `include` paths) are left out. Git output with Windows line ends is read correctly. When git
  cannot read the global settings the call fails; it never runs silently without them.
- With `sandbox.runAs` set (`GitClient.HooksOff`) these calls run with `core.hooksPath` set to an empty folder: no repository
  hook runs as the owner.
- Every other git call of `GitClient`, and every git call that publishes (`GitHubPublisher`, the Azure DevOps `GitPusher`,
  the integration push, the knowledge base branch, the published branch update), runs with `core.hooksPath` set to an empty
  folder and with `core.fsmonitor=false`. The settings go by `GIT_CONFIG_COUNT`, so argument lists do not change.
- Hooks that check a commit (`pre-commit`, `commit-msg`, `pre-merge-commit`) still run, with the narrow environment.

## Consequences

Good: a hook no longer sees tokens of the owner's environment or the owner's profile folder, and cannot start a program with
them by changing `core.fsmonitor` or planting a `reference-transaction` hook.

Bad: a hook that needs a variable outside the allow-list needs it in `passEnvironment`. A hook that restores from a private
feed loses the user-level NuGet credentials. With `sandbox.runAs` a commit is not checked by the repository's hooks. A git
older than 2.31 ignores the `GIT_CONFIG_COUNT` settings, and older than 2.32 ignores `GIT_CONFIG_GLOBAL`.

## Alternatives considered

- `-c` arguments instead of the environment: they change every argument list and break callers that read the first argument.
- Hooks off for every call: the checks of a commit would be lost.
- Copying the global file unchanged: a token in `http.extraheader` or in a URL rewrite would be readable by the hook.
