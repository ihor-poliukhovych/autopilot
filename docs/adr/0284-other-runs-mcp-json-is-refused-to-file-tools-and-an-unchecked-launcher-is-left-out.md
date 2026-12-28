# 0284. Other runs' mcp.json is refused to file tools, and a launcher that cannot be checked is left out

## Status

accepted

## Date

2026-12-28

## Context

ADR 0280 lets a project keep a server in its own `.mcp.json` and denies agents the `mcp.json` of runs in the `out` folder of their
own project. The security review of it left cases around that rule (issue 992). A scheduled run whose extra folders cover the
workspace could read the `mcp.json` of a run under `schedule-runs` or in another project's `out` folder. `Glob` could list such a file
by a pattern with braces. Some programs still looked in the agent's worktree for what they run and would get the server's `env`.
The owner approved on 2026-12-28 that a launcher Autopilot cannot check is left out with a reason.

This ADR refines ADR 0280; everything in 0280 that is not named here holds.

## Decision

- Rule `run-mcp-config` covers every `mcp.json` in a project folder of the run's real workspace, for every role, with or without a
  folder of run folders. It refuses a file tool (Read, Write, Edit, Grep, Glob) and a shell command that names the file. Under `out` and `schedule-runs` a run can start at any moment, so a search of them always needs a safe
  filter; another folder of a project needs one only when it holds such a file now. Not covered: `related/` (read-only copies of other
  repositories) and the run's own worktree when it lies inside a project folder.
- A path is judged by its text and also as the file system resolves it, with links followed on both sides, for this rule and
  for `project-mcp-file`. It is refused when any reading matches.
- Judging the paths of one call is capped (parts of a path, links and parts followed, entries of a folder walked); above a cap on parts or
  links the call is denied as `path-limit`, and a folder walk above its cap counts as holding a run config, so the search is denied
  as `run-mcp-config`. Links are followed in the system's order, so `..` after a link leaves the folder it leads to.
- A path or a link target that starts with two separators (`//`, `\\`), or with `\??\`, is denied by its text (`network-path`) and never followed,
  unless it lies in a folder of the run that is on a share itself. Such a word of a shell command is not followed either; the shell
  rules already refuse it as an absolute path, except in a command line the project's settings give exactly.
- `Glob` of such a folder takes only the simple shapes of a pattern that `Grep` takes as a glob.
- The prompt of a scheduled run that gets the `out` folder says which filters a search of it needs. The text is in the scheduled
  runner, not in the files ADR 0252 keeps for a person.
- A server of the project's file is left out, with a reason, when its program is `env`, `wsl`, `busybox`, `fish`, `deno`, `tsx`,
  an interpreter with a version in its name (`python3.12`, `node22`), any `npm` other than `--version` and `exec` or `x` without
  package with only a few known options before `--`, or any `bun` other than `--version` and `x` (Bun reads the current folder's `bunfig.toml` before it runs a file). `python3` stays checked like `python`. Autopilot does not try to resolve what they run.
- `php -c <ini>` and `php -e` no longer end the check of the script.
- An argument, or the value of `--name=`, that is one `${NAME}` reference and expands to a relative path, or to an option whose
  value is one, leaves the server out. The
  value is in no message. A reference to anything else (a key, a name, a URL) stays as written.

## Consequences

Good: the file tools of one run are refused the expanded `env` of another, and fewer programs can be fed a file of the worktree.

Bad: a project file that used one of these launchers stops giving its server until it names the program and full paths. A `${NAME}`
whose value only looks like a path (a key with a slash, a MIME type) now leaves the server out, as the same literal text does.
An agent needs a simple pattern to list an out folder. `pnpm`, `yarn`, `npx`, `npm exec`, `bun x` and `python -m` are still not
covered. The rules cover agent tools only, not code a build or test runs. A shell command that reaches such a file without naming it
(a wildcard, `grep -r`) is not covered when the workspace lies inside the run's worktree.

The list of launchers is not complete: it names programs known to look in the current folder, not every program that does. For
example `bunx`, `uv run`, `ts-node` and `nohup node server` are kept.

## Alternatives considered

- Resolve what a launcher runs to a full path: rejected by the owner's choice; each launcher has its own lookup rules, and a mistake
  would hand the server's `env` to a file of the worktree.
- Deny a search of the whole project folder of the workspace without a filter: rejected, it would refuse harmless searches of folders
  that hold no run.
