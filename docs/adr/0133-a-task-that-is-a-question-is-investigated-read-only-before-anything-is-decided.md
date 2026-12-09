# 0133. A task that is a question is investigated read-only before anything is decided

## Status

accepted

## Date

2026-12-09

## Context

A task from a tracker is sometimes a question, not a change of the code: "check whether we still call an external API",
"why a customer's loyalty points are missing". Triage knew two answers only, `agent-ready` and `needs-human`. A question
is never agent-ready, so triage parked it as `needs-human` and investigated nothing; the whole investigation then fell on
a person, who ran it by hand in a separate session. The word "investigate" did not occur anywhere in the code.

Triage has to stay a verdict about readiness, the agents must stay unable to write outside their role, and the tracker
write-back is designed apart (issues 406, 407 and 408: states, the comment after triage, the final comment).

## Decision

1. **The kind is a separate field, not a third label.** Triage answers `kind`: `change` (the default) or `investigate`.
   Whether a task is a question and whether it is ready are two different facts: a question has no readiness until it is
   answered. A task with `kind: investigate` is stored as `needs-human` (so a build or a project without investigations never
   runs it as a change) and carries `TriageResult.Kind = Investigate`. Results stored before the field read as `change`.
2. **A new agent role, `investigate`.** It runs in a detached worktree at the base branch, like triage. Its tools are `Read`,
   `Grep`, `Glob` and `Bash` limited to the read-only git commands. It has no `Edit`, `Write`, `MultiEdit` or
   `NotebookEdit` whatever `roles.investigate` says, and nothing it changes survives: after the run any changed file in the
   worktree is reverted and the run fails (the same second wall as the Spec step).
3. **Project tools only by name.** `investigate.mcp` maps a server of the project's `.mcp.json` to the exact tool names the
   investigation may call. A server that is not listed, or listed with no tool, gives the agent nothing; a wildcard is a
   settings error. Autopilot cannot know whether a tool of an outside server reads or writes, so the project says which
   ones are safe, and only those are allowed.
4. **The report** is structured: a short answer, the evidence (file and line, commit, or tool result), the affected scope, the
   ways to resolve it, a draft reply to the author of the question, and the tools that could not be used. It is stored in the
   task's run folder (`investigation.json` and `investigation.md`) and shown on the task page in the Investigation tab. A
   claim without evidence is marked unverified by the prompt; a tool that was missing is named, not guessed around.
5. **Three outcomes**, a fixed transition from the report to the task's triage result:
   - `needs-human`: the question with two or three options and a recommended one;
   - `close`: still `needs-human`, with a recommended one-click `close` option. Autopilot never closes a tracker item by itself
     on a model's word;
   - `agent-ready`: the report's acceptance criteria and write paths become the triage result, and the derived task (the
     `brief`) is added to the text the implementer reads, in memory, under its own heading; the tracker's text is unchanged
     and the task's text hash ignores the heading, so triage does not go stale.
   The new triage result is a plain `change`, so a task is investigated once for a given text and then follows the normal flow.
   An `agent-ready` report with no brief or no acceptance criteria is downgraded to `needs-human`, with a reason.
6. **Where it runs.** `AutopilotPipeline.TriageAsync` investigates right after triage every question that has no report for its
   current text, so `autopilot triage`, `autopilot run`, the pool and the UI all do it without further wiring.
   `autopilot investigate <id>` runs it by hand (also for a task triage did not call a question, and again after a report);
   the task page has an Investigate button that starts it as a background job.
7. **Settings** (`investigate`): `enabled` (default true; the agent can only read), `mcp`, `timeoutMinutes` (30), `maxToolCalls`
   (80) and `maxCostUsd` (no cap; passed to the agent as its budget). When it is off, a question stays `needs-human` for a
   person, as before.
8. **The tracker.** This record produces the report and its Markdown text. Posting it to the tracker belongs to the write-back
   of issues 407 and 408: when that lands, an `investigated` event can carry the report text (answer, evidence, draft reply)
   through the same outbox, write identity and idempotency rules. Until then nothing is written to a tracker.

## Consequences

Good: a question gets an answer with evidence without a person running the investigation; the person gets a decision or a
ready task; the agent cannot change the repository or reach a tool the project did not name; old results and old projects
keep working.

Bad: one more agent run per question (bounded by the time, call and cost limits). The triage prompt changed, so the
triage prompt version changed and stale `needs-human` items are re-triaged once (the automatic re-triage, ADR 0131 context).
The read-only promise for an outside MCP tool rests on the project's list.

## Alternatives considered

- A third triage label `investigate`. Rejected: every consumer of the label (pool, inbox, intake, write-back, counts) would
  need a new case, and a question that was answered would have to change label anyway.
- Letting the implementer role investigate. Rejected: it can write code and run the project's commands; an investigation
  must not.
- Closing the task automatically on a `close` outcome. Rejected for now: closing in a tracker is outward and a wrong close
  hides a real problem. A later setting can turn it on.
- Allowing a whole MCP server by name. Rejected: a server can have write tools.
