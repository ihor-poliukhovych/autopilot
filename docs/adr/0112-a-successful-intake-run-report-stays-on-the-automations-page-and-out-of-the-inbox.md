# 0112. A successful intake run report stays on the Automations page and out of the Inbox

## Status

accepted

## Date

2026-12-08

## Context

ADR 0101 made the GitHub intake a built-in automation and said it leaves "one Inbox report per run that found something".
In use the report (for example "19 issues read, 0 tasks created, 17 triaged ...") stayed in "Waits for you" until a person
dismissed it, although it asks nothing, and it raised the Inbox count. Task 911; the owner chose to take it out.

## Decision

This supersedes only the Inbox-report line of ADR 0101; the rest of 0101 stands.

- A run of the built-in intake that is done and does not start with `blocked`, `stopped` or `halted` adds nothing to the
  Inbox and nothing to its count. Its summary stays in the run list of the Automations page, which already shows the first
  line of each run.
- A run that failed, hit the time limit or starts with `blocked` still shows in the Inbox with its error, like any
  schedule (`ScheduleInbox`, "needs a look").
- No new notification feed is added: Autopilot has only in-page toasts.

## Consequences

Good: "Waits for you" holds only what asks for a person; the count is honest.

Bad: a person who wants the summary must open the Automations page.

## Alternatives considered

A non-blocking notification list: a new system for one message. Marking the report as read automatically: still a row and
a count until then.
