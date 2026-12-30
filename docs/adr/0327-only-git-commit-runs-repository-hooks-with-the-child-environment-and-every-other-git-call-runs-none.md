# 0327. Only git commit runs repository hooks, with the child environment; every other git call runs none

## Status

accepted

## Date

2026-12-30

## Context

Build and test commands start from the allow-list of `ChildEnvironment` with a fake profile folder (ADR 0187). The git calls of
the harness did not: `git commit` starts the hooks of the repository (husky, lint-staged, `npm test`), and those run files the
agent has just changed, with the full environment and the real profile of the owner. Other calls can start repository code as
well: `git add` starts `post-index-change`, `checkout` and `worktree add` start `post-checkout`, a merge starts `post-merge`
and `pre-merge-commit`, a push starts `reference-transaction` even with `--no-verify`, and `core.fsmonitor` names a program
that git starts on `add`, `status` and `diff`.

## Decision

- Only `git commit` of the harness runs the hooks of the repository (`GitClient.RunCommitAsync`, also used for the commit of
  the ADR renumbering). It starts from the `ChildEnvironment` allow-list plus the project's `passEnvironment`, with a fake
  profile folder (`ChildProfile`). Hooks that check a commit (`pre-commit`, `commit-msg`) still run.
- The owner's global git settings reach that commit through `GIT_CONFIG_GLOBAL`. The file is made for one commit by
  `git config --file <file> --list --includes -z` (`GlobalGitConfig`). Both global files count (`$XDG_CONFIG_HOME/git/config`
  and `~/.gitconfig`; `git config --global --list` reads only one of them, so each is read on its own; `GIT_CONFIG_GLOBAL`
  replaces both, as in git). The home folder is found in git's order, HOME, then HOMEDRIVE with HOMEPATH, then USERPROFILE
  (`GitExecutable.HomeFolder`, shared with the Windows git wrapper). Included files are expanded into it, and a path setting
  that starts with `~/` (`core.hooksPath`, `core.excludesFile`) is written with the owner's real home folder, because `HOME` in
  the hook is the fake folder. The file has a random name and mode 600, is deleted after the commit, and is never cached.
  Entries that carry a credential are left out: a key whose last part names a credential (`extraheader`, `password`, `token`,
  `secret`, `sslkey`, `proxyauth`), the `credential` section, and a URL with a user name. A section that only has such a word in
  its name stays: the `secrets` section of git-secrets (`secrets.patterns`, `secrets.providers`, `secrets.allowed`) reaches the
  commit hook. A failed read of the global settings fails the commit; it never runs silently without them.
- Every other git call of the harness runs with `core.hooksPath` set to an empty folder and `core.fsmonitor=false`, and with
  **today's environment**. That covers `add`, `reset`, `status`, `merge`, `merge --abort`, `checkout`, `branch`, `update-ref`,
  `worktree add`, the publishers (`GitHubPublisher`, the Azure DevOps `GitPusher`), the integration push, the knowledge base
  branch, the published branch update, and the direct calls of the pipeline (`checkout HEAD -- file`, `status`, `diff`).
  LFS, the SSH agent, credential helpers and proxies keep working, so a private Git LFS repository can still be cloned into a
  worktree and merged. The settings go by `GIT_CONFIG_COUNT`, so argument lists do not change.
- The empty hooks folder is not a fixed name: it is a random folder in the user's temp folder, mode 700 on Unix. It is looked at
  before every use; when it is not empty any more, or gone, a new one is made (`GitHooks.EmptyHooksFolder`).
- With `sandbox.runAs` set, `git commit` runs with hooks off as well. One place decides that: `GitHooks.OffFor(config)`, which
  `GitClient.ForConfig` applies for every pipeline client.

## Consequences

Good: a hook no longer sees tokens of the owner's environment or the owner's profile folder, a planted `post-index-change`,
`post-checkout` or `reference-transaction` hook does not run, and a configured `core.fsmonitor` program does not start.

Bad, and named on purpose:

- A clean merge of the harness runs no `pre-merge-commit` or `post-merge` hook, so a check that only a merge commit would
  fire is skipped; the gate and the merge gate check the merged tree instead.
- `pre-push` does not run for the knowledge base push and the integration push (`--no-verify` was set for some of them already),
  so an LFS upload that hangs on `pre-push` and a push check of the repository are skipped there. The owner's own pushes are unchanged.
- A hook of a commit that needs a variable outside the allow-list needs it in `passEnvironment`. A hook that restores from a
  private feed loses the user-level NuGet credentials.
- With `sandbox.runAs` a commit is not checked by the repository's hooks.
- A git older than 2.31 ignores the `GIT_CONFIG_COUNT` settings and older than 2.32 ignores `GIT_CONFIG_GLOBAL`.
- The check of the empty folder and its use are two steps; only the owner can write to the folder, so a gap exists only against
  code of the same user that is already running.

## Alternatives considered

- Hooks run with the narrow environment also for merge, checkout and worktree add (an earlier version of this change): a private
  Git LFS repository broke, because the SSH agent, credential helpers and proxies were gone.
- `-c` arguments instead of the environment: they change every argument list and break callers that read the first argument.
- Hooks off for every call: the checks of a commit would be lost.
- Copying the global file unchanged: a token in `http.extraheader` or in a URL rewrite would be readable by the hook.
