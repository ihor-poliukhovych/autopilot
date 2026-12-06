---
title: The Pool page (tiles, progress, slots, queue, waiting groups, estimate)
kind: feature
tags: [ui, pool, estimate, waiting, live, autopilot-mode]
status: current
updated: 2026-12-05
sources: [574, 525, 523, 507, 680, 767]
roles: [implementer, reviewer]
---
# The Pool page

Part 5 of the new look (#574, D-054), built on the shared base (`look-base.md`). Code: `js/pool.js` (the page),
`js/poolstatus.js` (pure mapping, run in Node by the tests), `js/poolunattended.js` (the settings panel and the cards
under the columns), the `/* ===== Pool page */` block of `app.css`. Tests: `PoolPageLookTests`, `PoolStatusUiTests`,
`PoolStatusMappingTests`, `PoolWaitingWebTests`; Core: `PoolWaitingTests`, `PoolEstimateTests`.

## What is on it, top to bottom

- **State bar**: "Pool", the state chip ("Running · 4 working", its tooltip is the one-sentence summary), started,
  slots and the integration branch; on the right the shared live indicator (every 10 s), one action and a "..." menu
  (Add tasks, Open the Pipeline). The action is "Pause pool" while a run works, otherwise "Run pool" or "Resume and run"
  with the timed-pause hint (`poolrun.js`, D-049). A pause shows its block with "Resume now" (and sign-in for an
  account problem); a self-check problem shows its alert.
- **Autopilot mode**: `poolBanner()` from `settingsautopilot.js`, then the self-check line.
- **Six tiles**: Running (working of concurrency), This run (merged of planned, from `GET /pool/tasks`, #507), Done
  (percent and time left), Queue (waiting for a slot), Waiting for you (red when above 0, first ids, link to the
  Inbox), Agent runs today (of the daily limit).
- **Progress**: the percent done and the time left in one line ("71 % done · about 18 h left, around 01:40",
  owner, 30 Nov: the five-step stepper Planned to Done is gone), the chips next to Running, the bar with one segment per group, the line
  "121 done (6 in this run) · 7 waiting for you · 19 waiting for another task · 13 waiting for a slot", what the estimate
  leaves out and the budget line.
- **Two columns**: Running now (slot, id, title, a small stepper Implement, Review, Gate, Merge with the stage name,
  time on the task; a research task has its own steps Research, Proposals, Report (D-096); a task that merged or got
  its report in the last two minutes stays as a muted "done" row with every dot done, `status.finished`) and the Queue (position, id, title, what it waits for, Put back for an interrupted task, the row
  menu: move to top, up, down, open, remove) on the left; Events (time, event, text, newest first) and Settings in
  effect on the right. "Change" opens the settings panel in place (`aria-controls="pool-editor"`).
- **Under the columns**: parked tasks, answers in Autopilot mode, the master's decisions. The Integration branch card is
  gone (#613): the state bar has the branch, the final PR link (while open, else "Open the final PR (draft)…" once tasks
  are merged) and a "N tasks merged" disclosure (`finalPrControl`, `mergedTasks` in `poolintegration.js`). A task's branch
  is in the meta line of the task panel (Task and Pipeline tabs).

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
same run once it falls below the limit; a run with nothing running ends and leaves them queued (ADR 0048). A wrong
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

Run a second UI on a copy of the workspace (`autopilot ui --port <p> --workspace <copy> --project dev-autopilot`),
never Run or Pause on the live page. On a copy the slots turn "interrupted" after a few minutes (no heartbeat), which
is a handy way to see Put back.
