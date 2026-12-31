# MCP servers

The read-only MCP servers of Autopilot.

## The MCP server

`autopilot mcp diagnostics --project <key>` is a read-only
[MCP](https://modelcontextprotocol.io) server over stdio
(`src/Autopilot.Cli/Commands/McpCommand.cs`; tool names in
`src/Autopilot.Core/Diagnostics/DiagnosticsMcp.cs`, the server in
`src/Autopilot.Diagnostics`). It serves the project's application log (a JSON Lines file
set in `modules.diagnostics`: `"type": "jsonl"` with `settings.path`). The pipeline starts it
for the triage and implementer agents itself; you can also add it to your own Claude Code
session to look at the same log. Nothing it offers can change the application.

Add it to Claude Code:

```powershell
claude mcp add diagnostics -- autopilot mcp diagnostics --project shop
```

Or in the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "diagnostics": {
      "command": "autopilot",
      "args": ["mcp", "diagnostics", "--project", "shop"]
    }
  }
}
```

Its tools (Claude Code names them `mcp__diagnostics__<tool>`):

| Tool | What it does |
|---|---|
| `list_recent_errors` | Recent errors grouped by exception type and route, most frequent first, with counts, first and last seen and a sample message; a good first call. |
| `get_error_details` | Up to 3 full samples (message, route, status code, duration, stack trace) of one error group, by exception type and optionally route. |
| `search_logs` | Log events whose message or exception contains a text, newest first, optionally only one level. |
| `get_endpoint_stats` | Per route: request count, failed requests, error rate and p50/p95 duration, busiest first. |

### Azure DevOps MCP server

`autopilot ado mcp --project <key or path>` is a second read-only MCP server over stdio
(`src/Autopilot.Cli/Commands/AzureDevOpsMcpCommand.cs`) for projects that use Azure DevOps. It
reads work items, pull requests and branches with your own `az login`; full guide in
[AZURE-DEVOPS-MCP.md](AZURE-DEVOPS-MCP.md).

```powershell
claude mcp add autopilot-ado -- autopilot ado mcp --project shop
```

Its tools (`mcp__autopilot-ado__<tool>`):

| Tool | What it does |
|---|---|
| `work_item_show` | One work item: id, revision and its fields. |
| `work_item_query` | Work items matching a WIQL query: id, type, state, title, assignee, tags. |
| `pull_request_list` | Pull requests of the repository, by status. |
| `pull_request_show` | One pull request: title, description, state, draft flag, branches, link. |
| `pull_request_threads` | The comment threads of a pull request with their comments. |
| `branch_list` | Branches with their head commit, optionally by name prefix. |
| `branch_compare` | Commits ahead and behind between two branches, and the common commit. |
| `repository_info` | Repository id, name, default branch, web and clone links. |
| `project_info` | Project id and name. |

## MCP servers for agents

A project can give its agents the MCP servers of its own `.mcp.json` (ADR 0174, which extends ADR 0133). Every agent run starts
with `--strict-mcp-config`, so a server reaches an agent only through the `mcp` setting of `autopilot.json`:

```json
"mcp": [
  {
    "server": "logs",
    "tools": {
      "triage": ["get_error_groups"],
      "build": ["get_error_groups", "get_error_details"]
    }
  }
]
```

- `server` is a name from the project's `.mcp.json`. `tools` lists, per step, the exact tool names that step may call. The steps
  are `triage`, `investigate`, `build` (the implementer and the red test), `review` and `schedule`. A step that is not listed
  gets nothing from the server. A wildcard, an empty name, a name with `__` or one outside letters, digits, `-`, `.` and `_` is
  refused on save, and the message names the value. Settings, section "MCP servers", edits it: a switch per server and the tools
  per step.
- The run passes the listed servers in its own MCP config file and allows `mcp__<server>__<tool>` for the listed tools only.
  Nothing from the user's or the repository's own Claude settings leaks in. The pool, "Implement now", a schedule and the CLI
  all use the same resolution. The Gate never calls an MCP tool, and Autopilot's own servers are unchanged.
- Off by default: a project without `mcp` runs as before.
- **A server that exists on one computer only** can live in the project's own `.mcp.json` in its workspace folder,
  `~/.autopilot/projects/<project>/.mcp.json`, next to `autopilot.json` (ADR 0280). A listed server is looked up there first, then in
  the repository's file; the same name in both: the local one wins, and `autopilot doctor` and the Settings page say so. The same
  rules apply (tools by exact name, `env` expanded into the run's own mcp.json only). `mcp-access.json` says per server which file
  it came from (`source`: `project` or `repository`). A `.mcp.json` in the repository or a worktree never counts as it. Names only,
  never values, in `mcp-access.json`, logs, doctor and Settings.
- **Write full paths in the project's own file.** A server starts in the agent's worktree: Claude Code ignores a `cwd` in the run's
  mcp.json. A relative path would then name a file the agent can write, and that code would get the server's `env`. So:
  - A command, an argument or the value of `--name=value` that names a file or folder next to the local file becomes a full path.
  - A server is left out when one of them looks like a relative path (it has a `/` or `\`, a file extension such as `.js`, or it
    is `.` or `..`) and nothing of that name is there. The same for the script of `node`, `python`, `ruby`, `php` or `perl`.
    Values with a slash that are not paths, such as `owner/repo` or a time zone, are left out too. The one exception is the image
    after `docker run` or `podman run`, with the command written as `docker` or `podman` (with `.exe` or without) or as a full path
    to it: a reference of a registry image (`mcp/server`, `ghcr.io/owner/repo:1.0`, `localhost:5000/owner/repo`) that names nothing
    next to the file is kept as written (ADR 0305). An image with a transport of podman before its first colon (`dir`, `docker`,
    `docker-archive`, `docker-daemon`, `oci`, `oci-archive`, `containers-storage`, `ostree`, `sif`, `tarball`) leaves the server
    out, so write the official `docker` image with a tag as `docker.io/library/docker:<tag>`. After an option that Autopilot does
    not know, or a short option with its value attached, the image is not looked for and every argument is judged as any other.
    An argument (or the value of `--name=`) that is one `${NAME}` and holds a relative path is left out too (ADR 0284).
  - An entry with a `cwd` is left out.
  - A bare command (`kb-server`) is written into the run's config as the full path that `PATH` gives; empty and relative entries of
    `PATH` are skipped.
  - A shell (`cmd`, `bash`, `sh`, `zsh`, `dash`, `pwsh`, `powershell`) looks up what it is given in the worktree. It is left out
    unless what it runs is the full path of a file that exists (`cmd /c C:/tools/start.cmd`, `bash /opt/kb/start.sh`,
    `pwsh -File C:/tools/start.ps1`). On Windows, instead of `"command": "cmd", "args": ["/c", "npx", "-y", "<package>"]` write
    `"command": "npx", "args": ["-y", "<package>"]`; better, install the package once and write `"command": "node"` with the full
    path of its script.
  - A launcher that looks in the worktree and cannot be checked is left out (ADR 0284): `env`, `wsl`, `busybox`, `fish`, `deno`,
    `tsx`, an interpreter with a version in its name (`python3.12`, `node22`), every `npm` except `--version` and `exec` or `x`
    of a named package with only options such as `-y` before `--` (the package's own options go after `--`, as in `npm exec pkg -- --port 1`; `--package=pkg` and `--package pkg` are accepted before `--` only for a plain registry name such as `@scope/pkg@1.2`, ADR 0304; `-p` is not accepted, as `npm exec` reads it as `--parseable`; with `--package` the first plain word, before or after `--`, is a command, which must be there and be a plain program name: ASCII letters, digits, `.`, `_` and `-`, starting with a letter or digit and not ending with a dot, so no path or URL; an interpreter, a shell, another launcher such as `npx`, `npm` or `bun`, a shell word such as `exec` or `eval`, and `true`, `false` and `null` are left out), and every `bun` except `--version` and `x` (Bun reads the folder's `bunfig.toml` first). Write the program itself (`python3`, `node`) with the full path of its script.
  - The list of launchers is not complete. For example `bunx`, `uv run`, `ts-node` and `nohup node server` are kept, though each
    can take files of the worktree.
  - What this does not cover: a program may still look for files in the worktree by itself. Examples are `python -m <module>`
    (Python searches the current folder first), `npx <package>` (it uses a `node_modules` of the current folder), `pnpm`, `yarn`,
    `npm exec`, `bun x`, `dotnet run`, a batch file that calls a bare program name, a relative path in an `env` value and a path glued to a short option. Use full paths to installed programs and scripts.
- **A project file that cannot be used fails closed.** When the file cannot be read or is not the expected JSON, no listed server is
  taken from the repository's file in its place; a broken entry blocks only its own name. The run log, `autopilot doctor` and the
  Settings page name the file and the problem.
- **What protects the file.** Agent tools cannot read, search or write it (rule `project-mcp-file`), wherever the workspace is.
  This is not a wall around the file: code that an agent's build or test runs executes as your own operating system user and can
  open it, as it can any other file of yours. So do not put secret values in it. Write `${NAME}` (or `${NAME:-default}`) in `env`
  and set the variable for Autopilot: the value is expanded only into the run's own mcp.json, which is deleted when the run ends.
  A run's file tools, and a shell command that names the file, are refused another run's mcp.json in any `out` or `schedule-runs`
  folder of the workspace (rule `run-mcp-config`, ADR 0284). A Grep or a Glob of such a folder needs a glob or pattern that
  cannot match it, such as `*.md`. A shell command that reaches the file without naming it (a wildcard, `grep -r`) is not covered
  when the workspace lies inside the run's worktree. A call whose paths are too long or follow too many links is denied
  (`path-limit`), and so is a path that starts with `//`, `\\` or `\??\` (`network-path`).
- A listed server that `.mcp.json` does not have is skipped and the run goes on. `autopilot doctor` and the Settings page warn
  about it; `autopilot doctor` also warns about a server that ends at once when started.
- `investigate.mcp` keeps working. When the `investigate` entries of `mcp` list a tool, they win and `investigate.mcp` is not
  read; otherwise `investigate.mcp` applies ([INVESTIGATE.md](INVESTIGATE.md)).
- A schedule's own `mcpServers` still allows the whole server, as before (an older exception). The `schedule` entry of `mcp`
  only adds the tools it lists by name.
- Every run writes `mcp-access.json` in its run folder with the servers and tools it was given, and the task page shows them in
  the log line of the step.
- **Which step used a server** (ADR 0283). An entry may have a `title` and an `icon` (an image file, relative to the project's
  config folder). A step or sub-step of the pipeline page whose run had at least one allowed call of the server shows its icon (or
  the first letter of the title in a round); the step shows the sum of its sub-steps. The tooltip says the title, the allowed calls,
  the denied calls and the tool names, never arguments or answers. It is read from the run's `hook-log.jsonl`; a server that was only
  given shows nothing. Failed calls and a server that did not start are not shown yet.
- No secret goes into the setting: a server takes its credentials from its own environment, as `.mcp.json` does.
- **The `env` block of a listed server is passed through** (ADR 0245). Autopilot copies the `env` block of the server's `.mcp.json`
  entry into the run's `mcp.json` and expands `${VAR}` and `${VAR:-default}` from its own environment when it writes the file.
  A literal value is copied as is; a renamed variable (`"USER": "${OTHER_USER}"`) gets the value of `OTHER_USER` under the name
  `USER`; an unset `${VAR}` without a default becomes an empty value. A server without `env` is written without it. Only the MCP
  server process gets these variables: Claude Code's and the agent's shell environment stay filtered.
- **A listed server is told which run starts it** (ADR 0282). Its `env` block also gets `AUTOPILOT_TASK_ID` (the task's id as the
  tracker or local list has it), `AUTOPILOT_TASK_TITLE`, `AUTOPILOT_STEP` (`triage`, `investigate`, `build`, `review` or
  `schedule`), `AUTOPILOT_RUN_ID` and `AUTOPILOT_PROJECT` (the project key). The run id is the schedule run's id for a schedule and
  the name of the agent run's folder (for example `3-implementer`) for a pipeline step. A run without a task (a scheduled run) has
  no task variables. A name in the server's own `env` block wins. A title arrives unchanged, a line break as one space. Built-in
  servers and the agent's shell get nothing new.
- The run's `mcp.json` is deleted when the agent run ends, whatever the end, and the agent's policy refuses Read, Grep, Glob and
  shell commands that name it.
- `mcp-access.json` and the step's log line list the variable names each server got (`MCP db: query (env: DB_MCP_CONNECTION_STRING)`),
  never values. `autopilot doctor` warns when a listed server's `env` refers to a `${VAR}` that is not set and has no default.
- **Agents do not change the repository's `.mcp.json`** with their file tools, and the merge gate rejects such a
  change (ADR 0337). A server in it that refers to an `ANTHROPIC_*` or `AUTOPILOT_*` variable is left out with a reason: move it to the project's own
  `.mcp.json`, or put the value in a variable with another name.
- **List read-only tools only.** Autopilot cannot tell whether an outside tool writes; that is a recommendation, not a check.

### Letting agents read production data

- Business data (for example client feedback) comes through a read-only admin endpoint of the application. The endpoint masks
  personal data on the server, returns structured data and has a rate limit. It is called with the identity the agent machine is
  signed in with, under the endpoint's normal admin authorization; no separate service identity is required.
- Logs and metrics come through the cloud provider's own API, with the identity the machine is signed in with.
- The agent reaches either one through an MCP server listed in the project's settings, with tools allowlisted by name. The same
  client can also be offered as a CLI command for scripts and schedules.
- Keep no production connection strings on the machine that runs the agents.
