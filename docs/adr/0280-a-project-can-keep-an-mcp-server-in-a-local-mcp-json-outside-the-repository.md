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
- A relative path in `command` (when it names a folder), in an argument written as `./x` or `../x`, and in `cwd` starts from the folder
  of the project's file. `cwd` is written into the run's mcp.json only for a server of that file.
- **Which file counts.** Only the file in the project's workspace folder, which Autopilot takes from its own workspace, never from
  the repository. A `.mcp.json` inside the repository or a worktree, including one an agent made, is never the project's file; a data
  folder that lies inside the repository is ignored.
- **Agents cannot read or write it.** `ToolPolicyEvaluator` denies, for every role and before any extra or read-only folder is
  considered, a file tool (Read, Write, Edit, MultiEdit, NotebookEdit), a search tool (Grep, Glob, also a glob or a search of the
  folders that hold the file) and any shell command that names a path ending in `.autopilot/projects/<name>/.mcp.json`. The path is
  judged by its text after `~`, environment variables (`$HOME`, `${HOME}`, `%USERPROFILE%`, `$env:USERPROFILE`), both slashes, letter
  case, `.` and `..`, quotes and trailing dots are taken out (rule `project-mcp-file`). No existing deny is changed.
- **Names only, never values.** `mcp-access.json` names the variables of each server (ADR 0245) and, when the project has a file,
  where each server came from (`source`: `project` or `repository`, and `overridesRepository`). Logs, `autopilot doctor` and the Settings
  page show server names, variable names and the file's path; never a value or the command line.
- `autopilot doctor` starts a server of the project's file for its MCP check, names the file, and says when a server of the project's
  file overrides one of the same name in the repository. The Settings page's MCP view shows the file of each server and the override.

## Consequences

A server can be private to one computer without a commit. The project's file can hold a command and credentials the repository never
sees, so the deny is part of the feature, not an extra. An 8.3 short name of the file on Windows is not understood by the text check;
agents also cannot start a process that names an absolute path in the shell, which this check does not replace.

## Alternatives considered

- Hide the file with `ToolPolicy.HiddenFiles` (ADR 0245) per run. Rejected: it needs the path of every run and does not cover the
  extra and read-only folders of a scheduled run, so the deny is by text instead.
- Let a `.mcp.json` in the repository's `.autopilot` folder count as the local file. Rejected: an agent can write there.
