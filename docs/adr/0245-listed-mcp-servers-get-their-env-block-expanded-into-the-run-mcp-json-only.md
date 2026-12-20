# 0245. Listed MCP servers get their `.mcp.json` env block, expanded by Autopilot into the run's mcp.json only

## Status

accepted

## Date

2026-12-20

## Context

ADR 0174 gives an agent the MCP servers of the project's `.mcp.json` that the `mcp` setting lists. The run's `mcp.json` kept only
`command` and `args`, so a server that gets its connection string through an `env` block (or renames a variable, `"USER":
"${OTHER_USER}"`) started without it, and a read-only data tool had no connection (issue 822, task 1163).

## Decision

- `McpServersOf` reads the `env` object of each listed entry; `McpServerSpec.Env` holds names and raw values as written.
- When Autopilot writes the run's `mcp.json` it copies that `env` block and expands `${VAR}` and `${VAR:-default}` from its own
  process environment. A literal value is copied as is. An unset (or empty) `${VAR}` without a default expands to an empty
  string; with a default it takes the default. A server without an `env` block is written as before (no `env` key).
- The values exist only in that file. It is deleted when the agent run ends (success, failure, cancel), and the agent's tool
  policy refuses Read, Grep, Glob and any shell command that names it (`ToolPolicy.HiddenFiles`, rule `hidden-file`).
- Claude Code's own environment and the agent's shell environment are unchanged: the filter does not let the variables through.
  Only the MCP server process gets them.
- `mcp-access.json` and the step's log line name the variable names per server, never values. `autopilot doctor` warns, naming the
  server and the variable, when a listed server's `env` refers to a `${VAR}` that is not set and has no default.

## Consequences

ADR 0174's credential boundary is refined, not removed: a credential the project's `.mcp.json` already declares for a server now
reaches that server, and nothing else. The settings still hold no secret. The agent cannot read the expanded values through the
file; a server that echoes its own environment back through a tool could still show them, so list read-only tools only.

## Alternatives considered

- Let the `mcp` setting name the variables a server may receive and pass them through the environment filter. Rejected: the
  variables would also reach Claude Code and the agent's shell, and a renamed variable (`"USER": "${OTHER_USER}"`) would not work.
- Write `${VAR}` references and let Claude Code expand them. Rejected: Claude Code's environment does not have the variables, by
  design, so the references would expand to nothing.
