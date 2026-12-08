# 0078. A tracker names its done states, and a tracker state alone proves no pipeline step

## Status

accepted

## Date

2026-12-07

## Context

A project can take its tasks from an external tracker (the Azure DevOps module). Which items are open is
decided by the project's query, and a query usually excludes only a few states. Team processes have more
states that mean "the work is finished" (for example Resolved, Rejected, Duplicate), and their names differ
from process to process. Items in such states were listed as open: they were triaged, could be added to
the pool, and raised questions for a person.

Three places each had their own idea of a finished state: the default query (Closed, Done, Removed), the
import of tracker items as local tasks (Closed, Done, Removed, Resolved, Completed), and the pipeline card
(done, closed, resolved, completed). The card also took a finished tracker state as proof that Autopilot
had merged the item, so an item that Autopilot never ran showed Qualify, Implement and Merge as done and
"Verify dev" as the step waiting for a person.

Module settings were strings only, so a list of states could not be written as a list.

## Decision

1. **A tracker module has a `doneStates` setting**: a list of state names, for example
   `"doneStates": ["Closed", "Removed", "Resolved"]`. Letter case and surrounding spaces do not count. A value
   that is not a list of non-empty strings is a settings problem, reported with the module's other
   problems.
2. **With the setting**, an item whose state is in the list is not in the list of open items. Asked for by
   id it is returned with `WorkItem.Finished` set: triage by id refuses it and the pool treats it as gone.
   The import closes the local copy of an item in one of these states; the configured list replaces the
   built-in one there.
3. *(Superseded by ADR 0115: without the setting the built-in list now applies to the list of open items too.)*
   **Without the setting nothing changes** in what is listed: the open items are what the query returns,
   and the import uses the built-in list. The built-in list (Closed, Done, Removed, Resolved, Completed)
   now lives in one place, `TrackerDoneStates`, and the pipeline card reads it too.
4. **A tracker state alone proves no pipeline step.** A finished state counts as "merged" on the card only
   for an item Autopilot worked on (a run that reached the agent, a pool entry or a running job). For an
   item it never worked on, only Start and Done are done, nothing in between is claimed, no step waits
   for a person, and the status says "Finished outside Autopilot". A merge decision, a pool merge and the
   `verified:` labels keep their meaning.
5. **A module setting may be a list.** A list in `modules.*.settings` is kept as its JSON text, checked by
   the module that owns the key, and written back as a list. Other kinds of value are refused as before.
6. The setting only filters what is read. Nothing is written to the tracker because of it.

## Consequences

Good: a project says once which states are finished, in its own words, and those items stop costing
triage runs and a person's attention. The card no longer claims work Autopilot did not do or asks a person
to verify it. One built-in list instead of three.

Bad: `WorkItem` gets one more property, and two callers (triage by id, the pool) check it. A project must
list its states itself; nothing reads them from the tracker's process. With the setting, an item that
moves into a done state disappears from the list, and its imported copy stays open until something
refreshes it: the import reads only the open list, so it closes a copy only when it still sees the item.
A setting whose text happens to be a JSON list would be written back as a list; no setting of the
existing modules has such a value.

## Alternatives considered

- **Change the default query or rewrite a custom one.** A custom query is the project's own text;
  rewriting it is fragile, and the default query cannot know a team's state names.
- **Filter by a built-in list when the setting is absent.** It would change which items existing projects
  see, and "Resolved" means finished in one process and "waits for testing" in another.
- **A string setting such as `Closed; Removed`**, like `stateMap`. It needs no change to how settings are
  read, but a list is the natural shape and state names may contain any punctuation.
- **Read the finished states from the tracker's process (state categories).** More calls and permissions,
  and the category still does not say what a team treats as finished for an agent.
- **Keep showing a finished item as merged on the card.** It is wrong for every item Autopilot did not
  work on, and it is what raised the misleading "Verify dev" step.
