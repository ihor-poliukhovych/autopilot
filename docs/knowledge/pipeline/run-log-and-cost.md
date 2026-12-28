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

Every step of a task's run is stored in the workspace database, table `agent_runs`, made by migration 039 and its columns by 040 (ADR 0201). The pipeline
writes triage, implementer (round 1 and 2), conflicts (the run that resolves a merge with the moved base),
reviewer (round 1 and 2), gate and publish. The pool adds the merge into the integration branch, the pool
master adds its own runs (role `master`), and inside a pool run every row carries the pool run id and the
task's attempt.

- A step is written when it starts and finished when it ends, so a step without an end is running.
- Tokens are the four counts of `TokenUsage`: input, output, cache read, cache creation.
- Cost is the CLI's own `total_cost_usd`: an API-price equivalent, not a bill. Null means the CLI reported
  none and the UI shows "n/a". Gate, publish and merge run no agent: zero tokens, cost 0.
- **Unknown usage (task 629).** When the agent output carries no token numbers (all four counts missing or zero and no
  context size), the step is stored with `usage_reported = 0`: the UI shows "unknown" for its tokens, never "0", and it
  adds nothing to any token total. A harness step (gate, publish, merge, setup, goal check, gate wait) uses no agent and
  is never "unknown". `AgentRunRecord.UsageKnown` / `UsageUnknown`, `AgentRunResult.UsageReported`. A row written
  before the column existed counts as unknown when it is an agent step with no tokens at all.
- **Context size** is stored in `context_tokens` only when the CLI output names it (`usage.context_tokens` or a
  top-level `context_tokens`); the model's context window (`contextWindow`) is a limit, not a use, and is not read.
  Not reported reads "unknown", never 0.
- **Slice total.** Each implementer step of a slice plan (the slice run, its extra round after a failed check and the
  fix after a slice review) is stored with its slice number (`slice` column). `AgentRunStore.SliceTotals(runs)` sums the
  tokens per slice with the largest context reported. A total that includes an unknown step says so
  ("1,145 tokens, incomplete: 1 step unknown"); when no step reported usage it reads "unknown". No budget, limit or stop
  uses these numbers.
- `AgentRunStore` (in `src/Autopilot.Core/Runs`) reads and writes the table. The table is made by migration
  `039-store-tables.sql`, its columns `outcome`, `details`, `usage_reported`, `context_tokens`, `slice`, `sign_in` and
  `process` are added to an older table by migration `040-store-columns`, and its indexes by `041-store-indexes.sql`
  (ADR 0201). The store itself runs no DDL.
- Read: `ForTask(id)`, `ForPipelineRun(runId)`, `AgentRunStore.Total(runs)`.

## On the Pipeline page

The detail panel loads `GET /api/projects/{key}/tasks/{id}/steps` for the selected task (D-031):

- **Log**: one collapsible block per step (Triage, Spec, Build, Gate, Merge) with its time range. A
  second attempt starts new blocks; the newest block is open, and so is a block with a failed line (marked red).
  Long logs scroll inside the block.
- **Cost**: the total at the top, the token sums (in, out, cache), one row per step (name, start, amount,
  tokens). "n/a" when the CLI reported no cost. Under the rows: "Tokens (task total)", one line per slice ("Slice 2:
  ... tokens · context ...") and one line per step with tokens and context (`cost.tokens`, `cost.slices`, `rows[].tokens`).
- A task with no stored steps (run before this change, or by an older pool) keeps the short log of its last run.

## Live sub-steps in the stepper

The steps read also returns `stages` and `live` (D-032, ADR 0158). Chips per step: Triage: none (its badge sits on the step, the step id stays `intake`); Spec: Spec; Build:
Red test, Fix (Code without a Red test), Green test, Conflicts, Review, 2nd opinion (only when it ran); Gate (id
`approve`): Builds, Tests pass, Scope, Security (full), Evidence; Merge: Draft PR ("PR <id>"), PR review, Merged, or
Pool branch, Recheck (full), Merged for a task the pool merges; Review guide when it ran. Only the chips the project's
pipeline runs are listed (see docs/VOCABULARY.md). A stored step sets done, problem or current (while it runs) and the
time; "(attempt N)" marks a retry. Without stored steps the pool slot's stage (`PoolStages`) lights its chip and the
earlier ones count as done. Verify has the chips dev and prod, which follow the `verified:dev` and `verified:prod`
labels. The current chip pulses; while one is current the panel refreshes every 4 seconds.

- **Who did it** (`by`): a badge at the chip's right end, the family of the model the step's run stored (OPUS, SONNET),
  CODE for a step of the harness, HUMAN for "PR review". A run that stored no model has no badge.
- **Review rounds**: one round is one "Review" chip. Two or more are groups "Round N" (`group`, `verdict`), each with
  the fix round after it; only the latest is open. Attempts of Build are groups "Attempt N" around them.
- **Gate checks** (`rules`): each chip's hover lists the rules of docs/GATE.md it covers; a failed one names the failed
  rule, from `gate-checks.txt` of the run folder. The gate writes `Check=running` when a check starts and its result when it ends: a check shows as running only between the two, and the gate stays the current step between its checks.

## Answering a question in the panel

When the selected task waits for a person, the panel shows the Inbox question card above the stepper (D-033):
pick an option (it only selects), add a note, then Save. The card stays while the panel refreshes.

## One panel on the Tasks and the Pipeline page

The detail on the right is the same component on both pages (D-036): task number, title and meta line, then
the tabs **Task** (the task's text, triage, comments and history), **Pipeline** (only for a task that went
through the pipeline: stepper, question card, Cost, Log) and **System diff** (when a diff page exists). From
Tasks it opens on Task, from Pipeline on Pipeline. The Pipeline tab looks like the earlier Autopilot Pipelines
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
