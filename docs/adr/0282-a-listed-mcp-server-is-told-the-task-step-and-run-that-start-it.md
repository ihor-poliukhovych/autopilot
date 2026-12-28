# 0282. A listed MCP server is told the task, step and run that start it

## Status

accepted

## Date

2026-12-26

## Context

ADR 0174 gives an agent the project's MCP servers, and ADR 0245 gives each its `.mcp.json` `env` block. A server is started anew for
every run but did not know for which task, so one that keeps a history or counts its use could only say "an agent asked" (issue 982).

## Decision

- The run's `mcp.json` entry of every listed project server gets these variables in its `env` block: `AUTOPILOT_TASK_ID` (the task's id
  as the tracker or local list has it), `AUTOPILOT_TASK_TITLE`, `AUTOPILOT_STEP` (`triage`, `investigate`, `build`, `review` or
  `schedule`, the step name of `ProjectMcpAccess`), `AUTOPILOT_RUN_ID` and `AUTOPILOT_PROJECT` (the project key).
- The run id of a schedule is the id of the schedule run; for a pipeline step it is the name of the agent run's folder (for example
  `3-implementer`), which is stable for that run.
- A run without a task (a scheduled run) leaves out the two task variables.
- A name in the server's own `env` block wins, and is expanded as in ADR 0245. The new values are literal and never expanded, so a
  title that contains `${...}` arrives unchanged. A title keeps quotes, backslashes and non-Latin letters; each line break (CR, LF or
  CRLF) becomes one space.
- Built-in servers (diagnostics, knowledge base, Azure DevOps and the other Autopilot servers) get nothing new, and the environment of
  Claude Code and of the agent's shell is unchanged.
- `mcp-access.json` and log lines name the variable names only, never values.

## Consequences

A listed server can attribute its use to a task and a step. The task title is shown to a server the project chose to list, no other.

## Alternatives considered

- Put the variables in the environment of Claude Code. Rejected: the agent's shell would see them (ADR 0245 keeps it filtered).
