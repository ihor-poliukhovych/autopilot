# 0321. Only the harness commit runs repository hooks, from a clean environment; every other git call runs with hooks off

## Status

accepted

## Date

2026-12-29

## Context

ADR 0187 gives the build and test children an allow-listed environment and a fake profile. The harness git calls did
not. Git starts the hooks of the repository from many calls, not only `commit`: `git add` runs `post-index-change`, and
`merge`, `checkout` and `worktree add` run `post-merge`, `post-checkout` and others. A hook runs files of the repository,
which the agent has just changed, with the full environment and the real profile of the owner.

A first design started the calls that can fire a hook (commit, merge, checkout, worktree add) from the allow-list. A probe
showed it was not enough: `git add` and `git reset` inside the commit path also start hook code, and cleaning the
environment of `worktree add` and `merge` would break LFS, the SSH agent, credentials and proxies, which they need.

## Decision

- Every harness git call except `git commit` runs with hooks off, `-c core.hooksPath=<empty folder>`, and with today's
  environment, so LFS, the SSH agent, credentials and proxies keep working. In `GitClient` this is the one private runner
  (add, reset, merge, merge --abort, checkout, branch, update-ref, worktree add and the rest) and `GitClient.RunAsync`,
  which the other parts use (the knowledge base branch, the published branch updater, the integration service, the ADR
  number repair). The calls that start `git` themselves also pass the hooks-off argument (`checkout HEAD -- file` of the
  pipeline, `rm --cached` of the revert) and the push of the final pull request. The push keeps `--no-verify`, but that skips
  only `pre-push`; git still runs `reference-transaction` when it updates the remote-tracking ref, so the hooks-off
  argument is needed too.
- Only `git commit` runs the repository's hooks, so a commit-msg hook that rejects a subject still rejects it. It starts
  from the allow-list of `ChildEnvironment` with a fake profile (`ChildProfile`). With `sandbox.runAs` set its hooks are
  off too. `GitHooks.OffFor(config)` is the one place that decides this; the callers pass its result to
  `GitClient.HooksOff`.
- The empty hooks folder is not a fixed name: it is made by `Directory.CreateTempSubdirectory` (a random name, owner only
  on Unix, the user's own temp folder on Windows). It is checked to be empty before each use; when anything is in it, a new
  folder is made and the old one is left alone.
- The owner's global settings still count for the commit. A fake `HOME` hides `~/.gitconfig` and the XDG file and changes
  what a path starting with `~/` means, so the harness reads the settings once with the real environment
  (`git config --list --includes --show-scope`, the entries of the global scope: both files, includes followed), expands a leading `~/` with the real home, and
  gives the result to the commit as one file by `GIT_CONFIG_GLOBAL`. A global `core.hooksPath` or `include.path` that starts
  with `~/` and `core.longpaths` or `safe.directory` therefore apply, and the file is deleted after the commit.

ADR 0187 is not edited; this record extends it to git.

## Consequences

Good: a hook cannot read the owner's tokens in the environment or the profile folders, and a hook cannot run at all in the
calls that need the full environment.

Bad: a commit hook that needs a variable outside the allow-list (for example a proxy setting) no longer sees it. Hooks
that other tools put in the repository (a `post-checkout` that installs dependencies, LFS hooks) do not run in the
harness's worktree calls; the harness's own worktree setup builds the project once before the agent (ADR 0216), and git
LFS itself works through its filters, not through hooks. A global config with a relative path that is read against the
fake profile, or one that git can read only with the real `HOME` (for example a `gpg` signing key store), is out of
reach for the commit; the harness turns signing off for its commits already.

## Alternatives considered

- Clean environment for commit, merge, checkout and worktree add: breaks LFS, the SSH agent and credentials, and misses
  the hooks of `add` and `reset`.
- Hooks off always: a hook that checks commit messages would stop working.
- A fixed `autopilot-no-hooks` folder in the temp folder: another process or user can put a hook there first.
