---
title: The Tasks page table
kind: feature
tags: [ui, tasks, table, groups, panel]
status: current
updated: 2026-11-29
sources: [436, 399, 567]
roles: [implementer, reviewer]
---
# The Tasks page table

The Tasks page (`src/Autopilot.Web/wwwroot/js/tasks.js`, rows in `tasks-table.js`) is one table (D-042).

## Layout

- **Head:** no page title. The stats strip shows All, Needs a person (red count when above 0), Agent-ready, Not
  triaged and Stale triage with their counts, and each one is also the triage filter (`aria-pressed`). Refresh,
  Group and "+ New task" sit on its right; the search row (search, Clear while filtered, "N of M") is under it.
- **Table:** columns Task, Triage, Autopilot steps, Labels, Last. Without a task in the address the table takes
  the page, at most 1440px wide and centred, and nothing is selected.
- **Open task:** a click on a row, or Enter, opens the shared panel (D-036) on its Task tab and sets
  `#/p/{key}/tasks/{id}`. The table narrows to number, title, steps and age. "Close" goes back to the whole table.
  Below 900px the open panel hides the list.
- **Phone (640px and below):** each row is a card (title, steps under it, age on the right) with 44px targets for
  the row, the checkbox area and the group chevron.

## Rows

- **Group:** chevron, `#id`, title, "group · N tasks", a progress bar with "x of y done", and its tree status in the
  steps column. A collapsed group hides its tasks; the state is remembered per project
  (`autopilot.tasks.tree.{key}` in localStorage).
- **Task:** `#id` and title; a meta line only when there is something to say (assignee, `queue #n`, parked,
  `depends on #n`). Triage pill: Agent-ready, Needs a person or Not triaged, with "stale" under it when the text
  changed since triage and "triage running" or "triage failed" for a triage job.
- **Steps:** the seven dots of the task's pipeline card (`cards` of the list response). Done dots are green; the
  current one is amber when a person is due (`actionDue`), accent and pulsing while an agent works, an accent
  ring while it waits for its turn, red on a problem. The line under the dots names the step and what waits
  there, for example "Merge · Review draft" or "Implement · Gate" during a run. No card, or a task still at Start, reads "Not started".
- **Closed task:** the tree has it but the list of open items does not, so it shows "Done · closed" and a grey title.
- **Labels:** P1 red, P2 amber, the rest plain. **Last:** the last run's end, else the triage time.

## Data and requests

- Opening the page sends one `GET /tasks` (no page size, so every open task has its triage and card) and one
  `GET /tasks/tree`. A filter (triage state or search) sends `GET /tasks?pageSize=25&page=n` and shows a flat
  list with a pager.
- Opening a task loads no list: the card comes from the list already loaded, the steps from
  `GET /tasks/{id}/steps`, the task text from `GET /tasks/{id}`.
- The 5 s poll runs only while a run or a triage job is active.

## Moving tasks

Checkboxes feed the selection bar (Move to group..., Add to the pool, Close). A row dragged onto a group row moves
into that group; dropped on the table's header row it leaves its group. Both go to
`POST /tasks/{id}/parent`, and `canMoveTo` from `tree.js` refuses a move into the task itself or its own
descendants.

## Width

The Tasks page sits in the centred page width (`--page-max`, 1400 px) like the header; the table fills it and the
list beside an open task is 520 px from 1200 px up, so the count chips fit on one line (D-048).
