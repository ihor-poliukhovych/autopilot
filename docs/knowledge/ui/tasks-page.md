---
title: The Tasks page (table, filters, Task tab)
kind: feature
tags: [ui, tasks, table, groups, panel, filters]
status: current
updated: 2027-01-02
sources: [436, 399, 567, 572, 842, 'D-068', 'D-086']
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
- A filtered tree keeps a group when a task inside it matches, and a group found by its own number or title with all
  its tasks (`pruneTree`, D-083). Only the search keeps a whole group; chips match tasks, never the group's own
  list item (`keptIds`), so State Open hides the closed tasks of an open group. Depends-on labels are not chips; they show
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
- **Status ring (task 586):** one small ring (`.dot.ring`, `ringOf` / `ringEl` in `js/task-row.js`) replaces the line
  of step dots. It fills by the share of steps done and takes the colour of the current step from the dot palette: done
  and running green (running pulses), failed or waits-for-you-in-the-pool red, human amber, not reached `--unlit`, waiting
  its turn a blue border (`.dot.cur`). The tooltip names the step and the state ("Step 3 of 8: Gate · failed"). A task
  whose last step failed shows a red ring. No new colours.
- **Phone (640 px and below):** each row is a card (title, steps under it, updated on the right), 44 px targets.

## A task open

- A row click or Enter opens the shared panel (D-036) on its Task tab and sets `#/p/{key}/tasks/{id}`. A group opens
  in the same panel; its Task tab is the group view (`renderTaskTab`). The panel shows at the top of its column and the
  page scrolls up to it when that top is above the screen (D-083). The grid is
  `340px minmax(0, 1fr)`: the list is 340 px, the same as the Pipeline list, and the panel takes the rest (D-068,
  it was 1 part to 2 in D-053).
- **Phone and narrow width (900 px and below):** an open task replaces the list: the list, the counts row and the
  filters are hidden (`.tasks-top.has-detail`, `.app-left`), the panel starts at the top, and a link "← All tasks"
  (`.back-to-list`, `data-action="all-tasks"`, `allTasksLink` in `pipeline.js`) stands above it. Opening a task there
  pushes a history entry (`listNavigation`), so the link and the browser's back button both show the same list: the page
  is not redrawn, so chips, search and the triage count filter stay, and the scroll goes back to where it was. The panel's
  ✕ goes the same way. The focus moves to the link, and after closing to the row of the task. Above
  900 px the list and the panel stand side by side and the link is not shown. The Pipeline page does the same
  (`.pipeline-page.pipe-open` hides its filters and list). Tests: `CompactTasksPageTests` (scenario `phone`) and
  `PipelineClosedTasksTests`.
- The panel always has the tabs Task, Pipeline and System diff (D-123). An empty tab has a faint label with a small
  hollow ring, stays clickable and shows one sentence: Pipeline "No run yet. Triage this task or add it to the pool to
  start one."; System diff "No run yet, so there is no change to show."; for a tracker work item never triaged or run,
  both say "This work item has not been triaged or run here yet." See `pipeline-page.md`.
- The list is a one-line tree (task 586), drawn by `treeTaskRow` in `js/task-row.js` on `.tree-row` (height
  `var(--h-control)` at least, indent lines from `::before`): chevron or indent, `#id` (mono, muted), the title on up to
  2 lines with an ellipsis after that (D-068; full title in the tooltip, the row grows), the status ring at the right end. A task under a group is indented one level;
  nested groups indent further. A group row has the chevron, a progress bar (closed out of all its tasks, `progressEl`; the count of open tasks is gone, D-068) and, when something waits, a
  small red "needs you" chip; clicking the chevron collapses it as on the Knowledge page. No checkboxes, triage, labels,
  meta, step dots or updated time (the time is only in the full table). The selected row has the `--sel` tint and a blue
  edge. "Close" goes back to the whole table. The Pipeline page list uses the same row.

## The Task tab (`renderDetail`)

Used by the Tasks page and, through the same panel, the Pipeline page. In order:
1. `.task-acts` (`data-part="task-actions"`): Start now and Add to pool as links; on the right Edit
   (`data-action="edit-task"`), Triage again (or Triage), Close task / Reopen.
2. In the **Details** window of the panel (`panel-actions.md`), not on the page: `.tfacts`: State (state · triage pill, "stale" note), Labels (chips, depends-on left out), Parent and Depends on
   (`#n` links with the title from the tree; on the Tasks page they open the task in place), Created (author · date ·
   updated date).
3. Also in Details: the triage reason with its risk and age, a running or failed triage; the models; History in a closed
   `<details>`.
4. The description in parts (`descriptionParts` in `descsections.js`), or the edit form. In `.task-body` (raised box) are
   the text before the first `##` heading and every section that draws a picture, a mockup or a file preview
   (`drawsPicture` in `imagerefs.js`: a stored or a tracker image, a relative link to an html or image file; a reference
   inside code does not count). The image viewer steps
   through the pictures of all parts (`joinImages`). The box is left out when nothing is open; "No description." shows only for an empty text.
   A description without `##` headings is shown whole. Only text lines are limited to `75ch`; mockups, previews and
   tables use the whole panel. A link to `docs/design/task-<id>-mockup.html` (the
   Spec step's `### Mockup` line) shows the mockup in a sandboxed frame (`.desc-mockup`, `data-part="mockup-preview"`)
   from `GET tasks/{id}/mockup`, with a link to open it in a new tab (D-086). Tests: `TaskDescriptionUiTests`,
   `TaskMockupEndpointTests`.
5. "Acceptance tests · N" (`acceptanceBlock`) with one line of summary beside the heading (`testsSummary`: "none of 8
   checked yet", "6 of 8 passed, 2 not checked yet"). The results are `acceptanceResults` of `GET tasks/{id}`, read by
   `AtResultReader` from the newest run that stored some, and `statesOf` matches them to the tests by text, so a test whose text
   changed since has no result. A row says passed, failed, "check by hand" (manual) or "not covered by a test"; the test
   or the reason is its tooltip. Manual and not covered count as neither passed nor failed. "Not checked yet" is said
   only in the summary.
   The line ends with the run the results are from, "(last run, refused)", "(last run, not published)" or "(published run)", and
   its tooltip has the local time of that run (`acceptanceRun`: `at`, `published`, `notPublished`; `resultsSource`). "Not published"
   is a run whose publish threw (cancelled, network) or whose publisher failed with no failed or not covered acceptance test
   (`notPublished` in `refused-at-results.json`); `task show` says "was not published" for it. A published run stores its results in `evidence.json`.
   A run that the merge gate or the publisher refused (GitHub and Azure DevOps too, which can refuse after the local publisher
   wrote `evidence.json`) stores them in `refused-at-results.json`; a later publish, also of a waiting draft, removes that file.
   A run that ends before the merge gate decides stores nothing, so the results of the run before stay: a red test step, a goal
   check that says no, a review finding that stands, no changes. `autopilot task show` says it too when the run was refused; the
   events for an HTTP task source carry only the results in `evidence.json`.
6. "Full text for the agent" with Open all / Fold all: one folded row per other `##` section with its number of list items
   or table rows, and the last row "Criteria from triage" (without this block the criteria stand under the tests). What a
   person opened stays open when the tab reads the task again. A folded body is `hidden="until-found"`, so the browser's
   search finds its text and opens the row; the global `[hidden]` rule in `app.css` leaves that value out. Tests:
   `TaskSectionsTests`, `TaskDescriptionPartsTests` (scenario `desc-parts`).
7. "Comments · N" with the add-comment box.

**Hook for task editing:** `editTaskForm({ key, task, onSaved, onCancel })` in `tasks.js` is the edit form Edit opens
(title, description, labels, Save changes, Cancel). The task-edit tasks (#371, #378-#382, #379) replace this function;
the Task tab only calls it. The full editor route `#/p/{key}/tasks/{id}/edit` (`taskedit.js`) is separate.

## Moving tasks

Checkboxes feed the selection bar (Move to group..., Add to the pool, Triage again, Close). A row dragged onto a
group row moves into that group; dropped on the header row it leaves its group. Both go to `POST /tasks/{id}/parent`,
and `canMoveTo` from `tree.js` refuses a move into the task itself or its own descendants.

## Groups on create and the Ungrouped row (task 836)

**On create.** A new task without a parent whose title has a Conventional Commits scope (`fix(gate): x`) goes into the
top-level group of that name ("gate", matched ignoring case; a task without children is not a group), which is made when
it is missing. The rule is `TaskGrouping.PlaceNew`, called by `LocalTaskService.Add` and by `Import` for `github:` ids,
so the web page, `task add`, scheduled runs, follow-ups and the GitHub intake all follow it. Tracker projects, tracker
and file imports, and tasks given a parent are left alone. `tasks.autoGroup: false` in `autopilot.json` turns it off
(default on). It never writes the undo of "Group automatically". Existing tasks are not moved. "Add a task to this
group" creates the task and then moves it; a scope group that this leaves empty and untouched is removed
(`TaskGrouping.DropUnusedGroup`, only on `POST /tasks/{id}/parent`).

**The row.** `GET /tasks/tree` has only groups at the root, then one node for the loose tasks: id 0, title "Ungrouped",
kind `ungrouped`, `parentId: null`, group counts. It is not stored and 0 is never a parent. No loose task, no node. The
page draws it last whatever the sort (dashed top border, muted name, "N tasks"). It only folds and unfolds (open by
default, remembered as `ungrouped` in `autopilot.tasks.tree.{key}`): no panel, route or checkbox. A task dropped on it
leaves its group (`parentId: null`); a group cannot be dropped there. Move to group does not list it, and the flat list,
the filters and "N of M" count real tasks only. Tests: `TaskAutoGroupTests`, `TaskAutoGroupApiTests`,
`TaskUngroupedRowTests`, `TaskAddGroupTests`.

## Triage again and stale triage

**Triage again** (bulk bar, `tasks-triage.js`) queues the ticked tasks one after another through the existing triage job
queue: `POST /tasks/{id}/triage`, then follow the job until it ends, then the next. While it runs the bar shows
"Triage again · n of m" (n = finished) with a progress bar and "Stop after this one". A 409 (another triage holds the
queue, for example the pool) is not shown: the queue waits for that job and asks again. A failed triage is counted and the
queue goes on; at the end one toast says how many, the selection is cleared and the list reloads.

A verdict stores the triage prompt version (`PromptVersion` in `TriageRecord`, a hash of the triage system prompt and schema,
`TriagePromptVersion`). When the version differs (or the record has none) the task is **Stale triage**: the row shows the chip,
`triage.stale` is true and `triage.rulesChanged` says why, and the stats strip / Triage chip filter "Stale triage" finds them.
`autopilot triage <id>` goes through the same pipeline and saves its verdict with the current version.

**Automatic re-triage (task 842).** Staleness keeps this meaning: only a changed triage prompt version makes a triage stale;
saving settings or rules files does not. The last version a project saw is kept in the workspace settings
(`triage.seenPromptVersion.<project>`). The first time the site starts (`AutoRetriageWatcher`) or the pool starts
(`InboxCommand.QueueAutoRetriageAsync`) with another version, and the project has stale needs-human items, one job of kind
`retriage-stale` runs `autopilot inbox retriage-stale`. It triages the items one at a time (`StaleTriageRetrier`), at most
`triage.autoRetriageMax` (default 20), each costing one agent run of the daily `pool.budget.maxAgentRuns`; when that is used up
it stops and the rest stay stale for the manual Re-triage. Agent-ready items and fresh triages are never touched.
`triage.autoRetriageOnRulesChange: false` turns it off (the version still counts as seen). The job shows in the job list.

**New task** (`showAddForm`): after Add task succeeds the form is cleared and closed (a second press while it posts is ignored)
and the toast stays. A task with no verdict shows a **Run triage** button in its Triage cell.

## Tests

`TasksLookTests` (chips, live indicator, Task tab, split), `TasksToolbarTests`, `CompactTasksPageTests`,
`TasksBulkTriageTests` (scenarios `bulk-triage`, `triage-queue`, `add-task`), `TriagePromptVersionTests`, `TasksPageRequestTests`, `TasksCentredWidthTests`, `SharedTaskPanelTests`; the Node harness is
`tests/Autopilot.Web.Tests/js/tasks-harness.mjs` (scenarios `look-filters`, `look-tasktab`).

## Lists redesign (task 646)

- **Toolbar**: the triage counts are one segmented filter (All, Needs you, Ready, Not triaged; counts in muted text); then
  "In the pool". Buttons: **Select** (toggle, same label), **Columns ▾**, Group ▾, **New task** (the one primary).
- **Wide list**: columns Task, Triage, Autopilot steps, Updated (Labels only after Columns ▾ → Labels, remembered in
  `autopilot.tasks.columns.{key}`); 52px rows, the title on one line with an ellipsis. No "parked · depends on" text in the
  row: it is the tooltip of the amber dot. Triage is one chip (Ready, Needs you, Not triaged); a verdict from older rules
  keeps its chip and gets a small ↻ with a tooltip. Checkboxes and the bulk bar (Move, Add to the pool, Triage again, Clear
  selection) exist only while Select is on.
- **Compact list** (task open, or a phone width): a tree of cards (`task-row.js`: `taskCard`, `groupNode`): #id and age,
  the bold title (two lines), the step dots and the next action as a pill. The selected card has a blue bar on the left.
- **Group bar** (task 838): in a group row the progress bar fills the Autopilot steps cell, as wide as the step dots of a
  task (one CSS rule: `.tt .sd, .tt .tt-gsum` in the wide list, `.cc-steps, .cg-sum` in the compact list). No "28 of 29"
  beside it: "28 of 29 done" is the bar's tooltip and `aria-valuetext`.
