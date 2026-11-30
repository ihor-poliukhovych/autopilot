---
title: The Tasks page (table, filters, Task tab)
kind: feature
tags: [ui, tasks, table, groups, panel, filters]
status: current
updated: 2026-11-29
sources: [436, 399, 567, 572]
roles: [implementer, reviewer]
---
# The Tasks page

The Tasks page (`src/Autopilot.Web/wwwroot/js/tasks.js`, rows in `tasks-table.js`, filters in `tasks-filter.js`) is
one table (D-042) in the new look (D-050, D-053). It builds on the shared base (`look-base.md`): `filterChip`,
`sortHeader`, `statusDot` and `liveIndicator`. Do not add page copies of these.

## Head (spans the list and the panel)

- **Row one** (`.tasks-toolbar`): the counts All, Needs a person (red when above 0), Agent-ready, Not triaged and Stale
  triage, each also the triage filter (`aria-pressed`), then "In the pool" (plain). On the right: the live indicator
  (no Refresh button), Group (automatic grouping and undo) and "+ New task". The run chip is only in the header.
- **Row two** (`.filters`): chips State, Triage, Step, Label, Parent; the "Flat list" toggle pill (remembered in
  `autopilot.tasks.view.{key}`); Clear while the filter differs from the default; the search box (250 px, "#id or words
  in the title"); "N of M" in mono.
- The head is built once (`renderList`), so typing, an open chip menu and the focus survive a reload.

## Filtering, sorting and requests

- Opening the page sends one `GET /tasks` (every open task, no page size) and one `GET /tasks/tree`. Chips, search,
  sort and the flat toggle work on that copy in the page (`tasks-filter.js`) and send no request; the search follows
  `TaskQuery` (title words, or the exact `#id`).
- The page opens on State = Open, so closed tasks show only when Closed is ticked. Clear goes back to that.
- A filtered tree keeps a group when a task inside it matches (`pruneTree`). Depends-on labels are not chips; they show
  as "Depends on".
- The column header is the shared `sortHeader`: Task (number), Triage, Autopilot steps (how far), Updated. No sort keeps
  the server's order; a sort orders siblings inside each group.
- The poll (5 s) runs only while a run or a triage job is active; otherwise the live indicator has the `idle` class and
  hides "every 5 s". Opening a task loads no list: the card comes from the loaded list, the steps from
  `GET /tasks/{id}/steps`, the text from `GET /tasks/{id}`.

## Table and rows

- Grid: lead (checkbox, group chevron) · Task · Triage 120 · Autopilot steps 236 · Labels 160 · Updated 80, rows padded
  10 px 16 px, labels wrap. Updated shows "13:02" today, else "27 Nov".
- **Group:** chevron, `#id`, title, "group · N tasks", progress bar, its tree status. Collapsed groups are remembered in
  `autopilot.tasks.tree.{key}`.
- **Task:** `#id` and title; a meta line only when there is something to say (assignee, `queue #n`, parked,
  `depends on #n`). Triage pill (22 px, dot): Agent-ready green, Needs a person amber, Not triaged dashed; "stale" or
  the triage job under it.
- **Steps:** the shared 12 px dots joined by 20 px lines: done green, the agent works green and pulsing, waits for you
  or failed red with a ring, waiting its turn a blue ring (`.dot.cur`). The line under it names the step and what waits
  ("Merge · Review draft"); green while an agent works, red when it waits for you.
- **Phone (640 px and below):** each row is a card (title, steps under it, updated on the right), 44 px targets.

## A task open

- A row click or Enter opens the shared panel (D-036) on its Task tab and sets `#/p/{key}/tasks/{id}`. The grid is
  `minmax(380px, 1fr) minmax(0, 2fr)` inside the centred width: the list takes 1 part, the panel 2 (D-053). Below
  900 px the panel replaces the list.
- The list is compact: `#id` and updated on the first line, a two-line title, the dots; no checkboxes, triage, labels
  or meta. The selected row has the `--sel` tint and a 4 px blue edge. "Close" goes back to the whole table.

## The Task tab (`renderDetail`)

Used by the Tasks page and, through the same panel, the Pipeline page. In order:
1. `.task-acts` (`data-part="task-actions"`): Start now and Add to pool as links; on the right Edit
   (`data-action="edit-task"`), Triage again (or Triage), Close task / Reopen.
2. `.tfacts`: State (state · triage pill, "stale" note), Labels (chips, depends-on left out), Parent and Depends on
   (`#n` links with the title from the tree; on the Tasks page they open the task in place), Created (author · date ·
   updated date).
3. The triage reason with its risk and age, a running or failed triage.
4. The description (`.task-body`, raised box), or the edit form.
5. "Comments · N" with the add-comment box, then History in a closed `<details>`.

**Hook for task editing:** `editTaskForm({ key, task, onSaved, onCancel })` in `tasks.js` is the edit form Edit opens
(title, description, labels, Save changes, Cancel). The task-edit tasks (#371, #378-#382, #379) replace this function;
the Task tab only calls it. The full editor route `#/p/{key}/tasks/{id}/edit` (`taskedit.js`) is separate.

## Moving tasks

Checkboxes feed the selection bar (Move to group..., Triage selected, Add to the pool, Close). A row dragged onto a
group row moves into that group; dropped on the header row it leaves its group. Both go to `POST /tasks/{id}/parent`,
and `canMoveTo` from `tree.js` refuses a move into the task itself or its own descendants.

## Tests

`TasksLookTests` (chips, live indicator, Task tab, split), `TasksToolbarTests`, `CompactTasksPageTests`,
`TasksPageRequestTests`, `TasksCentredWidthTests`, `SharedTaskPanelTests`; the Node harness is
`tests/Autopilot.Web.Tests/js/tasks-harness.mjs` (scenarios `look-filters`, `look-tasktab`).
