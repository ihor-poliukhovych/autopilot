---
title: The Pool page (tiles, progress, slots, queue, waiting groups, estimate)
kind: feature
tags: [ui, pool, estimate, waiting, live, autopilot-mode]
status: current
updated: 2026-12-08
sources: [574, 525, 523, 507, 680, 767, 831]
roles: [implementer, reviewer]
---
# The Pool page

Part 5 of the new look (#574, D-054), built on the shared base (`look-base.md`). Code: `js/pool.js` (the page),
`js/poolstatus.js` (pure mapping, run in Node by the tests), `js/poolunattended.js` (the settings panel and the cards
under the columns), the `/* ===== Pool page */` block of `app.css`. Tests: `PoolPageLookTests`, `PoolStatusUiTests`,
`PoolStatusMappingTests`, `PoolWaitingWebTests`; Core: `PoolWaitingTests`, `PoolEstimateTests`.

## What is on it, top to bottom

- **State bar** (#858, `poolStateLine` in `poolstatus.js`, drawn in `docs/design/button-design/page-pool.html`):
  "Pool", the state chip ("Running · 4 working", its tooltip is the one-sentence summary) and one sentence that says
  whether to press anything, with at most one step on the right: running (task 1193: the heading is only "Pool",
  "Pause" outlined and ⋯ with the red "Pause now", which asks first; no chip, no sentence, the time left is only on the
  dashboard card; `.pool-state` still carries `data-state="running"`), pausing and paused by you ("Resume"), usage limit ("Resume now", outlined
  while a start is scheduled), signed out ("Sign in" with the guide, and "Settings → account"), another pause
  ("Resume"), not running ("Run pool"), queue empty ("Pick tasks"), ready for you ("Open the final PR (draft)", or the
  "Final PR ↗" link once it is open), needs you ("Open the Inbox (N)"), done (the final PR link, "Run pool" outlined).
  Every Resume calls `POST /pool/resume`, which lifts any pause ("Pause pool" and "Pause now" alike) and starts a run.
  The site's pause banner is not shown on this page; it stays on the others. A self-check problem shows its alert.
- **Autopilot mode**: `poolBanner()` from `settingsautopilot.js`, then the self-check line.
- **Six tiles**: Running (working of concurrency), This run (merged of planned, from `GET /pool/tasks`, #507), Done
  (percent and time left), Queue (waiting for a slot), Waiting for you (red when above 0, first ids, link to the
  Inbox), Agent runs today (of the daily limit).
- **Progress**: the percent done and the time left in one line ("71 % done · about 18 h left, around 01:40",
  owner, 30 Nov: the five-step stepper Planned to Done is gone), the chips next to Running, the bar with one segment per group, the line
  "121 done (6 in this run) · 7 waiting for you · 19 waiting for another task · 13 waiting for a slot", what the estimate
  leaves out and the budget line.
- **Two columns**: Running now (slot, id, title, a small stepper Build, Review, Approve, Merge with the stage name,
  time on the task; a research task has its own steps Research, Proposals, Report (D-096); a task that merged or got
  its report in the last two minutes stays as a muted "done" row with every dot done, `status.finished`; a quiet ⋯ per
  row: Open in Pipeline, Live log (the task in Pipeline scrolled to its jobs, `#/p/<key>/pipeline/<id>/log`), Stop this task, which asks first and calls `POST /pool/slots/{taskId}/stop`) and the Queue
  (position, id, title, what it waits for, one action by status: Put back, Triage or "Answer ↗" to the Inbox; a quiet
  ⋯: Move to the top, Open in Pipeline, Remove from the pool with Undo for 10 s) on the left; Events (time, event, text, newest first) and Settings in
  effect on the right. "Change" opens the settings panel in place (`aria-controls="pool-editor"`).
- **Under the columns**: parked tasks, answers in Autopilot mode, the master's decisions. The Integration branch card is
  gone (#613): the meta line has the branch, the final PR link while it is open (#858: opening the draft is the "ready
  for you" step, or an item of the header's ⋯ in the other states) and a "N tasks merged" disclosure (`finalPrControl`, `mergedTasks` in `poolintegration.js`). A task's branch
  is in the meta line of the task panel (Task and Pipeline tabs).

## Planned: the lower panels, option (a) (task 831)

**Not built yet.** The section above is the page as it is today. A follow-up task builds this in `js/pool.js`,
`js/poolinsights.js` and the Pool block of `app.css`. Drawing: `docs/design/pool-lower-panels-mockup.html`.

Block order, top to bottom. The phone order is the same, in one column.

1. State bar.
2. Notices: pause, agent failure, Autopilot banner, self-check.
3. Dashboard card. Its ⋯ menu holds Add tasks, Open the Pipeline, a divider, Settings in effect… (the state bar's
   ⋯ items move here, so the menu does not exist twice).
4. Work panel, full width.
5. Events feed, full width, closed by default.
6. Parked tasks, answers in Autopilot mode, the master's decisions.

- **Work panel**: one panel with the tabs Running · Queued · Done today, a divider, then Insights. Counts: working /
  slots, waiting rows, done since local midnight; Insights has none; a tab with 0 stays. Default tab: Running when a
  task runs or just finished, else Queued when it has rows, else Running. The 10 s refresh keeps the tab and the focus.
  Tabs are `tablist` / `tab` / `tabpanel` with a roving tabindex (arrows, Home, End, Enter, Space).
  - Running and Queued keep today's rows and behaviour; the drag hint and Add tasks sit at the right end of the tab row
    (desktop, Queued only).
  - Done today: merged and reported tasks, newest first (time, task, Merged or Report, time taken), 8 rows then
    Show all. The follow-up task picks the data source.
  - Insights, aligned with #678: the total line, the speed and quality pairs as tiles ("not available", never 0), then
    one Calls / Tokens / Cost table with a By switch (Task, Model, Role, Pool run) in place of four tables. Warnings
    use `--amber` / `--amber-text`.
- **Events**: a collapsible feed (`details`). Closed, it shows today's count and the newest event on one line; open,
  every sentence wraps in full, with All events (n). Whether the open state is remembered is open.
- **Settings in effect**: the menu item opens a non-modal popover under ⋯ (a full-width sheet under the card on a
  phone) with today's rows and one primary Change, which opens the settings dialog. Escape, ✕ or a click outside
  closes it and returns the focus to ⋯. If the settings cannot be read it says so, offers Try again and disables
  Change.

## Whom a task waits for (#523)

`PoolWaiting.Classify` in Core is the one place: four groups (`you`, `otherTask`, `slot`, `pool`) and a reason code
(`PoolWaitCodes`). The status API sends `waiting` (one entry per task that is not running or merged, with `text` and
`waitsFor`) and `waitCounts`. Only `you` counts as "Waiting for you" on the tile, the bar and in the Inbox. The
order matters: a parked record wins, then "waits for N", then a slot held for a dependency, then a triage question
(the master answers it when unattended with the master on), then a pause, then a shared hot file or busy slots.
A park reason it does not know is `you`/`parked`, so add a case when `PoolRunner` gets a new reason.

The same `you` count is the pool's limit on human review load (task 680): with `pool.maxWaitingForYou` above 0 (per
project, default 0 = off, a negative value is a config problem), `PoolRunner` works the count out before it starts a
task, with `PoolWaiting.ClassifyQueue` and `Count` over its parked records, agent failures and tasks that need an
answer. At or above the limit the task stays queued (not parked) with a slot wait text that starts with
`PoolWaiting.ReviewLimitPrefix`; `Classify` puts it in the `pool` group with code `review-limit`, so a held task does
not count itself. Running tasks finish and merge. The count is read again on each pass, so queued tasks start in the
same run once it falls below the limit; a run with nothing running ends and leaves them queued (ADR 0050). A wrong
group for a new park reason therefore also stops or frees the pool.

## The estimate (#525)

`PoolEstimate.Compute` in Core, pure. Percent = merged of planned (the bar's numbers: integration merges since the last
final PR, merges into the base branch without one, merges of this run). Time left = tasks left / merges per hour over
the last 3 hours of this run (the window starts no earlier than the run), at least 3 merges; the range uses the 1 and 6 hour rates.
With fewer merges in this run (right after a restart) the rate comes from the gaps between the latest 20 merges of
the integration branch, earlier runs included, leaving out gaps over 2 hours (night, pause, usage limit); only with
fewer than 3 such gaps it says "not enough data yet". Tasks waiting for you or held by the pool are left out and named. The budget
line: agent runs of the last 24 h of the daily limit, and when it is reached at the rate of the last 3 hours.
`finishAt` is whole minutes: the page redraws only when the status JSON changes, so a value that moves every second
would redraw (and drop the focus) on every read.

## Checking it

Run a second UI on a copy of the workspace (`autopilot ui --port <p> --workspace <copy> --project autopilot`),
never Run or Pause on the live page. On a copy the slots turn "interrupted" after a few minutes (no heartbeat), which
is a handy way to see Put back.
