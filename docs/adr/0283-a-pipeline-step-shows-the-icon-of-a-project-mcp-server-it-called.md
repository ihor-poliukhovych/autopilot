# 0283. A pipeline step shows the icon of a project MCP server it called

## Status

accepted

## Date

2026-12-26

## Context

ADR 0174 lets a project give its agents MCP servers per step. Afterwards nobody sees whether a step used one:
`mcp-access.json` says what a step was given, and only the run's `hook-log.jsonl` holds the calls. The owner answered
the triage question (issue #980): build the display from the hook log that exists, and leave failed calls and the
"server did not start" case to a follow-up.

## Decision

- An entry of the `mcp` setting may have a `title` and an `icon`. The icon is a path relative to the project's config
  folder (`.autopilot`, or the workspace project folder), of type png, jpg, jpeg, gif, webp or svg. `ConfigLoader` refuses,
  naming the value, an absolute path, a path that leaves the config folder (`..`) and any other file type. A config
  without them loads as before.
- Code reads each run folder's `hook-log.jsonl` and counts, per server of the `mcp` setting, the allowed calls, the denied
  calls and the distinct tool names of `mcp__<server>__<tool>` calls (`McpUsage`). Built-in servers and other tools are not
  counted. No new hook, no parsing of the init event, and no failed-call count.
- The steps read (`GET /api/projects/{key}/tasks/{id}/steps`) puts a badge on each sub-step whose run called a server with
  at least one allowed call, and on its step with the sum over its sub-steps. A server that was only given, or only denied,
  shows nothing. The log is read while the run goes on, so the badge shows during the step and stays in the history.
- The badge is the icon, or the first letter of the title (else the server name) in a round. Its tooltip and screen-reader
  text are "<title>: N calls, M denied, tools: a, b". Never arguments or answers.
- `GET /api/projects/{key}/mcp-icons/{server}` returns only the configured icon file of that `mcp` entry with an image
  content type; any other name, a missing file or a path outside the config folder is 404.

## Consequences

Good: a person sees which steps used a project server, from data that is already recorded, with no change to the hook.

Bad: failed calls (a call the hook allowed that the server answered with an error) and a server that did not start are not
shown yet. A tool name is shown, so a tool name must not hold a secret (it never did: names are listed in the setting).

## Alternatives considered

- Also count failed calls and show a struck-out icon for a server that did not start: needs a new hook or the init event, which
  needs its own review; left to a follow-up.
- A global icon set per server name: a project's own file keeps the contract in its own config.
