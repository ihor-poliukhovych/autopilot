---
title: The Pipeline page and the task detail panel
kind: feature
tags: [ui, pipeline, table, detail-panel, steps, cost, log]
status: current
updated: 2026-12-02
sources: [571, 570, 406, 366, 451, 452]
roles: [implementer, reviewer]
---
# The Pipeline page and the task detail panel

Part 2 of the new look (#571, D-055), built on the shared base (`look-base.md`). Code: `js/pipeline-list.js` (the
table row, the compact list item, the mini stepper and its label, the stats, the filter options, the column sort),
`js/pipeline.js` (the page and `detailPanel`, which the Tasks page uses too), the `#571` blocks in `app.css`.

## The page

- **Bar**: the counts (Work items, Running, Needs you from the Inbox, Drafts to review, Not started, Stale triage)
  and the live indicator (reads every 10 s).
- **Filters**: the shared chips State, Step, Next, Label and Owner, Running only, Clear, the search (#id or title
  words) and "N of M". All filters work on the loaded list; nothing is sent to the server.
- **Table** (no task open): Work item, Next, Autopilot steps, Cost, Last. The header sorts by column and the choice is
  kept per project (`autopilot.pipeline.columns.<key>`); with no choice the activity order applies. A refresh keeps the
  row order; only a page load or a header click sorts again.
- **At 900 px and below** an open task replaces the list and its filters; a link "← All tasks" stands above the panel and,
  like the browser's back button, shows the list again with the same filters and scroll (see `tasks-page.md`).
- **Compact list** (a task open): 340 px beside the panel; the clicked task keeps its place on the screen. Each item is
  the one-line tree row of the Tasks list (`treeTaskRow` in `js/task-row.js`, task 586, `listItem` calls it): `#id`, the
  title on up to 2 lines (D-068), the `Last` age (`ageText`, the head of the list says `Work item` and `Last`) and the status
  ring at the right end (fills by steps done, colour of the current step, tooltip "Step 6 of 9: Approve · failed"). The row
  has no chevron gap (`noGap`), so `#id` starts at the left edge. No step dots or label line in it. The Tasks list is
  340 px too. The wide table keeps the mini stepper.

The dot states: done green, the current one pulses green while an agent runs it (also over a failed stage being
retried), red while it waits for a person, otherwise empty. The label under the dots: "Approve · Gate" while it
runs, "Triage · Answer the question", "Merge · Review the draft", "Done", "Not started".

## The detail panel

Tabs at the very top (Task, Pipeline, System diff), "Open in a new tab" and × (the Pipeline
page closes the panel and goes back to the table). The three tabs always show, on this page and on Tasks (D-123). For a
task with a run, System diff has the raw diff with a scope selector, and the explainer page below it when one exists.
An empty tab has a faint label with a small hollow ring, a tooltip ("No run yet", or "Not triaged or run here yet") and
a hidden " (empty)" for screen readers; it stays clickable and shows only one sentence:

- Pipeline, when the task has no run, job, triage, pool entry or stored step: "No run yet. Triage this task or add it to
  the pool to start one." A pool or triaged task with no run is not empty: it keeps the steps, with the same sentence.
- System diff, when the task has no run: "No run yet, so there is no change to show." Nothing is requested.
- Both, for a tracker work item (the task list is not local) with no pipeline here: "This work item has not been
  triaged or run here yet."

The first tab is Task from Tasks; from Pipeline it is Pipeline for a task with a pipeline (System diff while a draft
waits at Merge), else Task. Then the big number, the title, Edit task and Triage again (left
out on the Task tab, which has its own), and the meta line. The Task tab is the same content as on the Tasks page
(`renderTaskTab`): for a group, the group view with its tasks. The panel shows at the top of its column (D-083). The Pipeline tab, in order: the steps with their sub-steps,
Questions (answered ones on one line, the open one expanded on `--q-bg`), the background jobs and the run, Result and
notes, Cost (step with its tokens, start, amount, total) and Log (one track per stage; times shown as clock times, the
full time in the tooltip).

## Stages and sub-steps

Each stage shows its models short and once ("Opus 5.5", or "Sonnet 5.5 · Opus 5.5"), the roles with full ids in the
tooltip. Sub-steps are left-aligned chips at the width of the column. Within one attempt a sub-step is shown once
(owner, 30 Nov): its repeats merge into the chip of the first, with the state and time of the latest, so a retry that
passed turns the red chip green. Build, when it ran several attempts (owner, 6 Dec, task 762), groups its chips
under a header per attempt shaped like a sub-step pill: the arrow (▸ folded, ▾ open) in the place of the dot and the
colour of how the attempt ended (amber for a gate timeout or usage limit, red for a failure, green while it runs). The
header says only "Attempt N": to see why an attempt ended, open it (the reason is also its tooltip). Only the last
attempt is open. Other stages are
never grouped. The server numbers the attempt of each Build, Review and Approve chip (`PipelineSubStep.Attempt`): a new pool run (another
pipeline run id) or a new attempt within one starts the next group, because a run resumed after a reboot keeps attempt 1.
Within a group the chips keep the order they ran in and pending chips come last; one attempt has no header and looks as
before (`attemptGroups` in `js/pipeline.js`). The server adds the pending default chips after the last attempt's chips
only, and a gate that ran out of `gate.commandTimeoutMinutes` is amber (paused, like a usage limit) with that note, not
red: it judged nothing (`PipelineLiveSteps`). Only the last attempt can make Build, Review or Approve the failed step.

## No Runs pages (D-056)

There is no Runs list or run page. A run address (`#/p/<key>/runs/<id>`, `/run/<id>`, `/runs`) redirects: the router
reads the run and opens its task in the panel, or the Pipeline list without an id. The panel's run section folds the
gate report of the last run ("Gate report of run #N"), read from `GET /runs/<id>` when opened: verdict, build and
tests, size, base, findings, the draft text or the rejection reason, files, the end of the build and test log. The
stats bar adds "Person agrees with gate" once a person has recorded a decision.

## Server data

`PipelineCard.Cost` is the sum of `agent_runs.cost_usd` for the task (`AgentRunStore.CostByTask`), shown as `$7.85`
or `$12` from $10. `PoolRunningView.Slot` names the pool slot shown in the Next column.

## Lists and task page redesign (task 646)

- **Wide list**: Task, Autopilot steps (the shared step dots), Updated; the same 52px row as the Tasks list, no Triage
  column. The compact list beside the panel is the same card as on the Tasks page.
- **Task page pipeline**: step names above, big circles on one line, under each step an always-open list of sub-step pills
  (done bold with a green dot, not run grey and hollow, running a green pill, failed a red pill, paused amber, several attempts
  grouped under a folding header each, times only in tooltips). There is no dropdown and no Build summary line.
- **Cost**: "Cost $X at API prices" in the title, one row per run (name, when, price on the right).
  **Log**: one block per step with its time span, a bar on the left and a dark monospace block with one line per event.
