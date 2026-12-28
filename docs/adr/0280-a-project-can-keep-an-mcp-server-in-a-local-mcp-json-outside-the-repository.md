# 0280. A project can keep an MCP server in a local `.mcp.json` outside the repository

## Status

accepted

## Date

2026-12-26

## Context

ADR 0174 finds a server of the `mcp` setting only in the repository's `.mcp.json`, and ADR 0245 passes its `env` block into the
run's mcp.json. A server that exists on one computer only (for example a local knowledge base of the person who runs the pool) would
have its start command committed to a shared repository, where it is wrong for everybody else (issue 981, task 1255). A person
approved the design, including the deny rule below and the one change it needs in `ToolPolicyEvaluator`.

## Decision

- A project may have its own `.mcp.json` in its workspace folder, `~/.autopilot/projects/<project>/.mcp.json`, next to `autopilot.json`.
  Same format as the repository's file.
- A server of the `mcp` setting is looked up there first, then in the repository's file. The same name in both: the project's file
  wins. Without a project file everything is as before.
- The same rules as ADR 0174 and 0245: tools by exact name, the `env` block expanded into the run's own mcp.json only.
- **No relative path reaches the worktree.** A server starts in the agent's worktree, and Claude Code ignores a `cwd` in the run's
  mcp.json (checked with Claude Code 2.1.332: a stdio server given a `cwd` through `--mcp-config` started in the folder of the run).
  So a command, argument or `--name=value` of the project's file that names a file or folder next to it becomes a full path; a
  server is left out, with a reason, when one looks like a relative path and nothing is there, when the script of an interpreter is
  not there, or when the entry has a `cwd`. A shell (`cmd`, `bash`, `sh`, `zsh`, `dash`, `pwsh`, `powershell`) is kept only when
  what it runs is the full path of a file that exists. A bare command is written as the full path that `PATH` gives, skipping
  empty and relative entries. No `cwd` is written into a run's mcp.json, for either file. What a program looks up by
  itself (`python -m`, `npx`, a relative path in `env`) is not covered; `docs/MCP.md` says so.
- **Fail closed.** A project file that cannot be read or parsed, or has no `mcpServers` object, blocks every listed name: the
  repository's server of that name is not used instead. A broken entry blocks its own name. A server a schedule picks and the `mcp`
  setting lists follows the same rules.
- **Which file counts.** Only the file in the project's workspace folder, which Autopilot takes from its own workspace, never from
  the repository. A `.mcp.json` inside the repository or a worktree, including one an agent made, is never the project's file; a data
  folder that lies inside the repository is ignored.
- **Agent tools cannot read or write it.** `ToolPolicyEvaluator` denies, for every role and before any extra or read-only folder is
  considered, a file tool (Read, Write, Edit, MultiEdit, NotebookEdit), a search tool (Grep, Glob, also a glob or a search of the
  folders that hold the file) and any shell command that names it (rule `project-mcp-file`). The path is judged twice: by its text
  (it ends in `.autopilot/projects/<name>/.mcp.json`) and against the projects folder of the run's real workspace, which can be
  anywhere. `~`, environment variables, both slashes, letter case, `.` and `..`, quotes, trailing dots and Windows 8.3 names are
  taken out first. A relative glob in the worktree that cannot reach the workspace (`.autopilot/**/*.md`) stays allowed. No existing
  deny is changed. The plan for a separate agent user (ADR 0111) also denies the file.
- **Other runs' mcp.json.** A run that may read a project's out folder can neither read nor write any `mcp.json` in it, and a Grep
  there needs a filter that cannot match one (rule `run-mcp-config`): it holds the expanded `env` of that run.
- **Names only, never values.** `mcp-access.json` names the variables of each server (ADR 0245) and, when the project has a file,
  where each server came from (`source`: `project` or `repository`, and `overridesRepository`). Logs, `autopilot doctor` and the Settings
  page show server names, variable names, the file's path and why a server is left out; never a value or the command line.
- `autopilot doctor` starts a server of the project's file for its MCP check, names the file, and says when a server of the project's
  file overrides one of the same name in the repository. The Settings page's MCP view shows the file of each server and the override.

## Consequences

A server can be private to one computer without a commit. The project's file can hold a command and credentials the repository never
sees, so the deny is part of the feature, not an extra.

The deny covers agent tools only. Code that an agent's build or test runs executes with the rights of the same operating system
user and could open the file, as it could any other file of that user. A project file should therefore hold `${NAME}` references,
which Autopilot expands from its own environment (ADR 0245), not secret values.

An entry of the project's file that relies on a working folder or on relative paths that do not exist is left out and has to be
written with full paths.

## Alternatives considered

- Hide the file with `ToolPolicy.HiddenFiles` (ADR 0245) per run. Rejected: it needs the path of every run and does not cover the
  extra and read-only folders of a scheduled run, so the deny is by text instead.
- Let a `.mcp.json` in the repository's `.autopilot` folder count as the local file. Rejected: an agent can write there.
