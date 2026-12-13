# 0174. A project can give its agents MCP servers from its .mcp.json, with tools allowed per step

## Status

accepted

## Date

2026-12-13

## Context

Every agent run starts with `--strict-mcp-config` and gets only Autopilot's own servers. A project server reached an agent
only through `investigate.mcp`, the read-only Investigate step (ADR 0133). Triage, Build and Review could not use a project
tool. The motivating case: a project has its own read-only MCP server that returns production errors and masked client
feedback. Triage should read it to decide whether a bug is real and how big it is, and the implementer should read it to
reproduce the error. Without it a project gives the agent shell access to a cloud CLI, which is far more access than the job
needs.

## Decision

This extends ADR 0133. It does not replace it.

1. **A project setting `mcp`.** A list of entries. Each names a server of the project's own `.mcp.json` (`server`) and, per
   step (`triage`, `investigate`, `build`, `review`, `schedule`), the exact tool names that step may call (`tools`). A step
   that is not listed gets nothing from that server. Unset: no project server in any run, as before.
2. **Names only.** A tool is allowed by its exact name, as `mcp__<server>__<tool>`. A whole server is never allowed at once.
   `ConfigLoader` refuses, naming the value, a wildcard or empty tool, a tool or server name with `__`, a name outside
   letters, digits, `-`, `.` and `_`, and a step that does not exist. No secret goes into the setting: a server takes its
   credentials from its own environment.
3. **One place for every entry point.** The pipeline resolves the access for the role of each agent run (triage, build for the
   implementer and the red test, review, investigate), so the pool, "Implement now" and the CLI behave alike. The servers go
   only into the run's own MCP config file; `--strict-mcp-config` stays, so nothing from the user's or the repository's own
   settings leaks in. Autopilot's built-in servers are unchanged. The Gate stays plain code and never calls an MCP tool.
4. **A missing server is skipped.** A listed server that `.mcp.json` does not have is left out of the run, and the run goes
   on. `autopilot doctor` and the Settings page warn about it. `autopilot doctor` also warns about a listed server that
   ends at once when it is started.
5. **Which one wins for Investigate.** When the `investigate` entries of `mcp` list a tool, they decide the investigation's
   servers and tools, and `investigate.mcp` is not read. Only when `mcp` lists none does `investigate.mcp` apply, so no
   stored config changes behaviour.
6. **Schedules keep their older access.** A schedule's own `mcpServers` still allows the whole server (`mcp__<server>`), as
   before. This is an older exception to the rule of names only, and could be narrowed later. The `schedule` entry of `mcp`
   only adds the tools it lists by name.
7. **Every run records what it was given.** The run folder holds `mcp-access.json` (step, servers with tools, listed servers
   that were missing), and the task page shows it in the log line of the step.
8. **Read-only is a recommendation.** Autopilot cannot tell whether an outside tool writes. The docs say to list read-only
   tools only.

## Consequences

- A project that does not set `mcp` runs exactly as before; the arguments of every run are unchanged.
- Triage, Build and Review can now read a project's production data through a server the project chose and limited by name.
- A tool a person lists is trusted to be read-only; a wrong listing gives that step the power of the tool.
- The older per-schedule whole-server access stays until a later decision narrows it.

## Alternatives considered

- **Per-schedule `mcpServers` becomes name-only too.** This would make every entry point follow the rule of names only. It was
  decided against because it changes how existing schedules behave without being asked, and it would break stored configs.
- **Drop the `schedule` entry of `mcp`.** This would leave schedules with whole-server access only. It was decided against
  because the item asks for a by-name way for schedules as well.
- **Keep project servers in the Investigate step only.** This is the state before this record. It leaves Triage, Build and
  Review with shell access to a cloud CLI as the only way to read production data, which is far wider than the job needs.
