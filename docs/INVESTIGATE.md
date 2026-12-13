# Investigate tasks

A task is sometimes a question, not a change: "check whether we still call an external API", "why a customer's loyalty
points are missing". Triage recognises it (`kind: investigate`), and Autopilot investigates it itself, read-only, and writes a
report. Decision record: [ADR 0133](adr/0133-a-task-that-is-a-question-is-investigated-read-only-before-anything-is-decided.md).

## What happens

1. Triage marks the task `kind: investigate` (held as needs-human until it is answered).
2. Right after triage (`autopilot triage`, `autopilot run`, the pool, the UI) an investigation agent runs in a detached
   worktree. It reads the code and the git history, and calls only the tools of `investigate.mcp`. It can write nothing:
   its role has no write tool, and a file it changes anyway is reverted and fails the run.
3. The report is stored in the task's run folder (`investigation.md`, `investigation.json`) and shown in the task page's
   **Investigation** tab: the answer first, then the evidence, the affected scope, the options and a draft reply to the author.
4. The task gets one outcome:

| Outcome | What the task becomes |
|---|---|
| needs a decision | `needs-human` with the question, two or three options and a recommended one |
| close, no change needed | `needs-human` with a recommended one-click "Close the task" option (Autopilot never closes a tracker item by itself) |
| agent-ready | `agent-ready` with the report's acceptance criteria and write paths; the derived task is added to the text the implementer reads |

A question is investigated once for its current text. `autopilot investigate <id>` (or **Investigate** on the task page) runs
it again, also for a task triage called a change.

## Settings

```json
"investigate": {
  "enabled": true,
  "mcp": { "logs": ["search_logs", "get_error_details"], "tracker": ["get_item"] },
  "timeoutMinutes": 30,
  "maxToolCalls": 80,
  "maxCostUsd": 2.0
}
```

- `enabled`: on by default; the agent can only read. Off: a question stays `needs-human` for a person.
- `mcp`: a server name of the project's `.mcp.json`, and for it the exact tool names the investigation may call. A server that
  is not listed, or listed with no tool, gives the agent nothing. A wildcard is refused. List only tools that read: Autopilot
  cannot tell whether an outside tool writes.
  **Which setting wins:** the project setting `mcp` (see "MCP servers for agents" in [MCP.md](MCP.md), ADR 0174) has an
  `investigate` entry per server. When it lists a tool for the investigation, it decides the servers and tools and
  `investigate.mcp` is not read. Only when `mcp` lists none does `investigate.mcp` apply, so an existing config keeps its tools.
- `timeoutMinutes`, `maxToolCalls`, `maxCostUsd`: the time and budget of one investigation (`maxCostUsd` is passed to the
  agent as its budget; no cap when unset).
- `roles.investigate` can narrow the read tools; it can never add a write tool.

## The tracker

Showing the report in a tracker (a comment on the item) belongs to the write-back issues
[#407](https://github.com/ihor-poliukhovych/autopilot/issues/407) and
[#408](https://github.com/ihor-poliukhovych/autopilot/issues/408). Until they land, the report is in the task page and the run
folder, and nothing is written to the tracker.

## Examples

- "Check whether we still call an external API": the report says no, with the search and the last commit that used it; the
  outcome is agent-ready ("remove the dead client") or close.
- "Why is a customer's loyalty points balance missing?": the report reads the code that awards points and, if the project
  allows a read-only database tool, the customer's rows; it ends with a question for a person when the fix is a data repair.
