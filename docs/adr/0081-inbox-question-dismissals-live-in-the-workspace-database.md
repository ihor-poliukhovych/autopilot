# 0081. Inbox question dismissals live in the workspace database

## Status

accepted

## Date

2026-12-07

## Context

A question in the Inbox stayed there until someone answered it or triage asked again. In a tracker project the Inbox
cannot take the answer (`canAnswer` is false there because the project has no local tasks, not because the question
is old), so a question about work that was already done could never be removed. A tracker item has no task history
where a dismissal could say who did it and when. The Inbox already keeps dismissals of schedule, sync, report and
self-update items (#857) in `inbox-dismissed.json`, one time per item.

## Decision

A dismissed question is one row in the new workspace table `inbox_question_dismissals`, keyed by project, item id
and the time of the triage it hid, with who dismissed it and when. The Inbox hides a question only when a row exists
for its item and its current triage time, so a later triage that asks a new question shows again. Restore (Undo)
deletes the rows of the item. For a local-task project the task history also gets "Question dismissed by <who>" and the
task stays open. Nothing is written to a tracker.

The web Inbox uses `POST /inbox/question/{id}/dismiss` and `/restore`; the CLI has `autopilot inbox dismiss question <id>`,
`inbox restore question <id>` and `inbox retriage <id>` (the same triage as `autopilot triage <id>`). The older kinds keep
their JSON file.

## Consequences

Good: dismissal works the same for tracker and local-task projects, records who and when for both, and survives a
new triage correctly. The CLI and the page share one store.

Bad: two stores of Inbox dismissals exist (the JSON file for items that tell, the table for questions) until the older
kinds are moved over.

## Alternatives considered

The existing JSON file with a stored time: simpler, but it has no place for who and when beyond a changed value format, and
the person who dismissed a tracker item is not recorded anywhere else. A tracker comment: writes to a system the
project owns and needs an integration decision (ADR 0073). Dismiss on local tasks only: leaves the reported
tracker case unsolved.
