# 0073. Task events are written back to the tracker item through a built-in connector

## Status

accepted

## Date

2026-12-07

## Context

A project whose tasks come from a tracker wants the tracker item to show what Autopilot did with it: that a run
started, that a pull request is open, that a person has to answer a question, that the work was merged or failed.
Today the pool raises these events (ADR 0033) but only a command of the owner's can act on them, and triage is the
only step that writes to a work item (ADR 0018). A team should get the comments without writing a script, and the
same setting should work for a project on any tracker.

Three ways to do the write were compared:

- A. A built-in connector: a small tracker-neutral write interface with one implementation per tracker, on the
  client and the sign-in the project already configured.
- B. A command line per action (`az`, `gh`, a script).
- C. A call of a tool of an MCP server the repository declares.

ADR 0025 says an external system is reached through a typed connector with tiers and an audit record for every write,
never through a raw command. ADR 0018 already made the Azure DevOps write-back idempotent and draft-only. ADR 0017
makes the local task the hub, so the tracker item of a task is its external id.

## Decision

`sync.writeBack` in the project settings maps task events to writes on the task's tracker item. It is off when absent.

```json
"sync": { "writeBack": { "mode": "preview", "events": {
  "started": { "comment": "Autopilot started task #{taskNumber}.", "state": "Active" },
  "pull-request": { "comment": "Pull request: {pullRequest}", "tag": "has-pr" } } } }
```

- **Events** are the seven of ADR 0033: `queued`, `started`, `pull-request`, `needs-human`, `merged`, `done`,
  `failed`. A rule holds a `comment` template, a `tag` and a `state`; each part is optional. The placeholders are
  `{taskNumber}`, `{externalId}`, `{title}`, `{event}`, `{state}`, `{branch}`, `{pullRequest}` and `{reason}`. An
  unknown event, an unknown placeholder or an empty rule is a settings error. Only a task with an external id is
  written back.
- **Modes**: `off` (default), `preview` and `on`. In preview the rendered write is stored and put on the task's
  history, and nothing is sent. A previewed event is never sent later.
- **The writer is option A**, a built-in connector. `ITrackerWriteBackConnector` is the write tier of a tracker for
  this feature: add one comment, add one tag, set one state. It has no call that deletes, closes or reassigns, so it
  has no destructive tier. The mechanism (settings, outbox, preview, history) is in the core and knows no tracker; a
  tracker adds one class. The first implementation is Azure DevOps, on the existing `IAzureDevOpsWriteback`.
- **Identity**: the connector signs in as the project's tracker module is configured (`auth`: a personal access
  token, the Azure CLI sign-in or a service principal). The publisher's settings block wins over the work items'
  block, as it does for pull requests, so a project can read as a person and write as a service identity.
- **No duplicate**: every event has an idempotency key (project, task, event, details). The write is stored in a
  persistent outbox of its own before it is sent and a key is written at most once, also after a restart. The
  comment carries the key in its visible reference line (`ref:event:<key>`, ADR 0018), so a write that reached the
  tracker but was not recorded posts no second comment. A tag and a state are compared before they are set, and a
  finished item is never moved.
- **Retries**: a failed write stays in the outbox and is tried again after 5 s, 30 s, 2 min and 10 min, beside the
  pool; the pool never waits for it and never fails because of it. What is still pending goes out when the next
  pool run starts. While the mode is `off` or `preview`, pending writes are held.
- **Audit**: every write, preview, refusal and final failure is an entry of kind `write-back` on the task's history,
  with the comment text, so the task page shows it. `autopilot sync write-back` lists the last ones per project.
- **Secrets**: a comment in which the redactor finds a token, key, password or connection string is refused, is
  not stored and is not sent.

The settings shape stays open: a rule may later get another kind of action (run a command, as `sync.onChange` does
for the whole event) without changing the keys that exist now. Opening a pull request and posting a review through
the same connector are a follow-up; the agent's own steps keep reading through MCP servers.

## Consequences

Good: a team gets comments on its work items with a few lines of settings and no script; preview shows the exact
text before anything leaves the machine; the write uses the checks ADR 0018 already has; the core mechanism serves
any tracker.

Bad: each tracker needs its own connector class before write-back works for it (until then the write stays pending
with a plain reason); there is a second outbox to keep; the event list is the pool's, so a step the pool does not
run (verification after a release) has no event yet; one event of one task writes one comment, so a second start of
the same task adds none.

## Alternatives considered

- B, a command line per action: works for any tracker at once, but the text of an event would reach a command line,
  every project would carry its own scripts and sign-in, and ADR 0025 rules out raw commands as the way to an
  external system. `sync.onChange` remains for a team that wants a script.
- C, a tool of the repository's MCP server: reuses what an agent session already has, but Autopilot would need an
  MCP client, the tool's tier and its safety on a retry would be unknown to Autopilot, and the identity would be
  whatever the server was started with.
- Writing from the triage and publish steps directly, as triage does today: no shared preview, outbox or settings,
  and each new event would be new code.
- Updating one comment in place instead of adding one per event: rejected in ADR 0018 (needs the comment id, loses
  the history).
