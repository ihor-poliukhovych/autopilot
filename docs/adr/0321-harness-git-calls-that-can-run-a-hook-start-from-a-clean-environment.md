# 0321. Harness git calls that can run a hook start from a clean environment

## Status

accepted

## Date

2026-12-29

## Context

ADR 0187 gives the build and test children an allow-listed environment and a fake profile. The harness git calls did
not: `git commit`, `merge`, `checkout` and `worktree add` can start the hooks of the repository, which run files the
agent has just changed, and they ran with the full environment and the real profile of the owner.

## Decision

- The hook-capable harness git calls of `GitClient` (commit, merge, checkout, worktree add) start from the allow-list
  of `ChildEnvironment` with a per-call fake profile (`ChildProfile`). The owner's global git config is passed by
  `GIT_CONFIG_GLOBAL` (the caller's value, else `~/.gitconfig`, else the XDG file), so settings such as
  `core.longpaths` and `safe.directory` still apply. Hooks that check a commit still run and can still reject it.
- With `sandbox.runAs` set, these calls run with `-c core.hooksPath=<empty folder>`: no repository hook runs as the
  owner (`GitClient.HooksOff`).
- Calls that cannot fire a hook (status, rev-parse, diff, reads) are unchanged.

ADR 0187 is not edited; this record extends it to the git calls.

## Consequences

Good: a hook cannot read the owner's tokens in the environment or the profile folders.

Bad: a hook that needs a variable outside the allow-list (for example a proxy setting) no longer sees it.

## Alternatives considered

- Switch hooks off always: hooks that check commit messages would stop working.
- Clean every git call: reads and status run no repository code, and the cost is a profile folder per call.
