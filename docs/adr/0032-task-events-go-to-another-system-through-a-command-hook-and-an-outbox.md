# 0032. Task events go to another system through a command hook and an outbox

## Status

accepted

## Date

2026-12-03

## Context

Task 588 (D-077). A team that keeps its tasks in its own system wants to hear when something happens to a task here:
queued, started, a pull request, a question for a person, merged, done or failed. Building an API client for every
tracker is the thing D-025 says not to do before someone asks. The call also runs a command the owner configured and
decides which environment that command sees, so the secrets rule of D-006 applies.

## Decision

`sync.onChange` in the project settings holds one `command` and a list of `events`. It is off when absent. For a task
that has an external id (task 587) and an event in the list, the pool writes the event to a persistent outbox in the
project's Autopilot folder, then runs the command with the event as JSON on standard input, with a 10 second timeout.

- The command gets `ChildEnvironment` plus the project's `passEnvironment` and nothing else.
- Every event has an idempotency key (project, task, event, details). A delivered key is never sent again, also not
  after a restart. The key is also in the payload so the script can ignore a repeat.
- A failed delivery stays in the outbox and is tried again after 5 s, 30 s, 2 min and 10 min. The waits run beside the
  pool; the pool never waits for the command and never fails because of it.
- A failing command sets one warning on the project and one Inbox entry, not one per event. A later success clears it.
- The last deliveries are visible with `autopilot sync log` and on the project Settings page.

## Consequences

Good: any tracker can be reached with a ten line script; nothing is lost when the pool restarts; a broken script
cannot stop the pool or flood the Inbox; the secrets boundary is the one that already exists.

Bad: the command is trusted configuration and runs with the rights of the user (only the owner may set it, see
docs/SYNC.md); delivery is at least once, so a script must use the key; the outbox is another file store to keep.

## Alternatives considered

- A built-in client per tracker: more code to keep, one set of credentials per tracker, and D-025 says to build
  these only when asked.
- A webhook URL: needs a listener on the other side and a place to keep a token; a command reuses `passEnvironment`.
- No outbox, retry in memory: loses events when the pool restarts.
