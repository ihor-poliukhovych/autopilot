# 0115. Without doneStates a tracker uses the built-in list to leave finished items out

## Status

accepted

## Date

2026-12-08

## Context

ADR 0078 gave a tracker module the `doneStates` setting and decided in rule 3 that without it nothing changes:
the open items are what the query returns. The built-in list of finished states (Closed, Done, Removed, Resolved,
Completed) was used only by the import and the pipeline card.

The default query leaves out only Closed, Done and Removed. An item moved to Resolved or Completed, or one that a
custom query lets through, stayed in the list of open items and kept its question in the Inbox, while the pipeline
card already called it finished. Nothing in setup leads a person to the setting.

## Decision

1. **When `doneStates` is not set or is empty, the built-in list (`TrackerDoneStates.BuiltIn`) decides which
   items are finished.** The list of open items leaves them out, an item asked for by id is returned with
   `WorkItem.Finished` set, and the import closes their local copy, as with a configured list.
2. **A configured `doneStates` replaces the built-in list**, as before. A project whose process has other
   finished states, or whose "Resolved" means "waits for testing", sets the list itself.
3. **Doctor** says which list is in use: the built-in states when the setting is not set.
4. This replaces rule 3 of ADR 0078 ("without the setting nothing changes"). Its other rules stand.

## Consequences

Good: the list of open items, the import and the pipeline card agree without any setup, and finished items stop
costing triage runs and Inbox questions in every tracker project.

Bad: a project whose query deliberately lists Resolved or Completed items as open now stops seeing them until it
sets `doneStates` to a list without those states.

## Alternatives considered

- **Only suggest `doneStates` at setup and warn about open items in finished-looking states.** It leaves the bug
  in every project where nobody sets it, and the warning needs the tracker's state names.
- **Read the finished states from the tracker's process.** More calls and permissions, and the category does not
  say what a team treats as finished for an agent.
- **Keep ADR 0078 rule 3.** It keeps the disagreement between the list of open items and the card.
