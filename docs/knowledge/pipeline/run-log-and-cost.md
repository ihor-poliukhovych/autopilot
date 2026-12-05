---
title: Run log, cost and the shared task panel
kind: feature
tags: [pipeline, pool, cost, tokens, run-log]
status: current
updated: 2026-11-29
sources: [451, 366, 452, 567]
roles: [implementer, reviewer]
---
# Run log by stage and the cost of a task

Every step of a task's run is stored in the workspace database, table `agent_runs` (D-030). The pipeline
writes triage, implementer (round 1 and 2), conflicts (the run that resolves a merge with the moved base),
reviewer (round 1 and 2), gate and publish. The pool adds the merge into the integration branch, the pool
master adds its own runs (role `master`), and inside a pool run every row carries the pool run id and the
task's attempt.

- A step is written when it starts and finished when it ends, so a step without an end is running.
- Tokens are the four counts of `TokenUsage`: input, output, cache read, cache creation.
- Cost is the CLI's own `total_cost_usd`: an API-price equivalent, not a bill. Null means the CLI reported
  none and the UI shows "n/a". Gate, publish and merge run no agent: zero tokens, cost 0.
- `AgentRunStore` (in `src/Autopilot.Core/Runs`) creates the table itself; there is no numbered migration,
  so the schema version stays and an older running pool keeps working after a UI-only deploy.
- Read: `ForTask(id)`, `ForPipelineRun(runId)`, `AgentRunStore.Total(runs)`.

## On the Pipeline page

The detail panel loads `GET /api/projects/{key}/tasks/{id}/steps` for the selected task (D-031):

- **Log**: one collapsible block per stage (Qualify, Implement, Review, Gate, Merge) with its time range. A
  second attempt starts new blocks; the newest block is open, and so is a block with a failed line (marked red).
  Long logs scroll inside the block.
- **Cost**: the total at the top, the token sums (in, out, cache), one row per step (name, start, amount,
  tokens). "n/a" when the CLI reported no cost.
- A task with no stored steps (run before this change, or by an older pool) keeps the short log of its last run.

## Live sub-steps in the stepper

The steps read also returns `stages` and `live` (D-032). Chips per stage: Qualify: Triage; Implement:
Implementer N, Review N, Conflicts, Gate, Publish; Merge: Waiting to merge, Merge into pool branch. A stored
step sets done, problem or current (while it runs) and the time; "(attempt N)" marks a retry. Without stored
steps the pool slot's stage (`PoolStages`) lights its chip and the earlier ones count as done. Verify dev and
prod read "Not run by the pool" for pool tasks. The current chip pulses; while one is current the panel
refreshes every 4 seconds.

## Answering a question in the panel

When the selected task waits for a person, the panel shows the Inbox question card above the stepper (D-033):
pick an option (it only selects), add a note, then Save. The card stays while the panel refreshes.

## One panel on the Tasks and the Pipeline page

The detail on the right is the same component on both pages (D-036): task number, title and meta line, then
the tabs **Task** (the task's text, triage, comments and history), **Pipeline** (only for a task that went
through the pipeline: stepper, question card, Cost, Log) and **System diff** (when a diff page exists). From
Tasks it opens on Task, from Pipeline on Pipeline. The Pipeline tab looks like the GoOps Autopilot Pipelines
panel: stations on one track, a ring on the current one, step pills, "Cost ... at API prices" and "Log".

## Running only

"Running only" shows the tasks a background job runs and the tasks the pool runs now (`poolRunning` in the task
list: stage, attempt, since). Their rows sort first and show the stage and its time (D-044).

## Opening a task shows the panel at the top

A click on a row only marks that row; the panel shows at the top of its column, and when that top is above the screen
the page scrolls up to it (`revealPanel` in `pipeline.js`, used by the Tasks page too). The detail column has
`overflow-anchor: none`. A group opens in the same tabbed panel; its Task tab is the group view (D-083).

## Questions in the panel

The steps read returns `questions` (question, asked at, answer, answered at) from the task's history. The panel
shows answered questions on one line each and expands only the open one with its answer card (D-046).

## The live indicator

`liveIndicator({ every, onRefresh })` in `dom.js` (D-047) is the one component for pages that read themselves:
`start()` reads every N s while the tab is visible, `stop()` ends it, and `beat(ok)` marks a read. The Pipeline
page and the Pool stats strip use it. The Pipeline header has no Inbox or Runs links and no Refresh button.

## Decision buttons

"I merged it" / "I rejected it" show only for a single-task draft. A card with `byPool` (the pool run log names
the task, or it is in the pool) shows the run log link and a line about the final PR instead (D-051).
