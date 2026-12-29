---
title: Autopilot mode, the agent answers questions for a person
kind: feature
tags: [pool, pool-master, autopilot-mode, ui]
status: current
updated: 2026-12-06
sources: [359, 360, 361, 431, 791]
roles: [triage, implementer, reviewer]
---
# Autopilot mode

The pool master can also review the questions of tasks outside the pool, on a click: see [master-review-outside-pool.md](master-review-outside-pool.md).

When it is on, the pool master answers the questions that normally wait for a person, so tasks keep moving.
The categories in `pool.master.stayHuman` still wait for a person. The effective list is the project's own list when it sets one; otherwise secrets and paid in Autopilot mode (all six categories with the mode off; ADR 0214, which supersedes 0188). It is shown in Settings and by `GET /api/autopilot-mode`, and `autopilot doctor` warns when it covers more than secrets and paid. A master review that ended `not-run` (usage limit, runner down) is not a review: the question is reviewed again after the limit's reset time (30 minutes for another failure). Merging into
main stays with a person.

## Where it is set

- One switch for the whole workspace (every project at once): the setting `pool.autopilotMode` in the
  workspace database (`WorkspaceSettings`). There is no per-project or pool-level value of the mode (D-038);
  `pool.master.stayHuman` stays per project.
- The switch is the "Autopilot mode" pill in the site header, on every page (`PUT /api/autopilot-mode`).
  Turning it on asks once, with one confirm dialog. Turning it off is at once.
- The Pool page shows the state: the badge with "Back to normal", or a line that it is off.
- After the switch-on, `wwwroot/js/warp.js` plays a 2-second warp of light streaks over the page; a key or a
  click skips it, reduced motion gets a short fade.
- The old key `pool.master.answerHumanQuestions` in `autopilot.json` counts only while the switch was never
  set. The pool moves it to the switch and deletes it when it starts; "Back to normal" deletes it too.

## What the pool does with it

- Each answer is a master decision with `selfAnsweredForHuman`, its category and reason.
- The Pool page lists them under "Answered in Autopilot mode", each with Undo (it reopens the question and
  parks the task again, `SelfAnsweredAudit`). `POOL-REPORT.md` has the same section.

## Options, the chosen fact and the default (task 749, ADR 0036)

- A question with options is answered by option number. A number outside the list is no answer (no free-text
  fallback) and the task is parked. The pick is written into the task as `Decided (pool master): option N — <text>`
  before the second triage runs.
- When the second triage still says needs-human, the mode applies the question's recommended option instead of
  parking: the task gets `Assumed (pool master): option N — <text>`, a self-answered decision with Undo is stored, and
  the task goes on (`PoolRunner.ApplyDefaultAsync`, `IPoolTasks.AcceptAssumptionAsync`).
- It does not apply the default, and parks as before, when the mode is off, there is no recommended option, the
  category is contracts, stored-data, rules, settings, secrets, paid or in `pool.master.stayHuman`, the text is about
  security or authentication (`MasterGuard.IsSecurityOrAuth`, also under topic `other`), or the task's write paths
  match a risk path (`PoolRunOptions.RiskPaths`).
- Undo (`SelfAnsweredAudit`) removes the assumption (`MasterGuard.RetractAnswers`), reopens the question and parks the
  task again.

## A person's answer lifts the security deferral (ADR 0226)

When a person answered the task's question (a comment from `TriageAnswer.Record`: the Inbox or `task answer`) and the
task text has not been edited since (the master's own appended answer lines are not edits; its rewrite of the task at budget end is), the master does not hold the task for security again
(the `security` label, a question about loosening a check, a master answer with rule `security`). It writes the history
line "decided by a person on <date>" and the task goes on. A master answer, an assumption or a decision undone with
Undo does not count, and a changed text brings the hold back. Secrets and the other stayHuman categories are unchanged.
Separately from the master, a task labelled `security` gets no agent work until its history holds an answer to a question
([ADR 0312](../../adr/0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md)).

## Parked tasks

The mode also looks at parked tasks again, may give one extra attempt and verifies "already done" tasks:
see [parked tasks](parked-recheck.md).

## The self-check

While the mode is on, the pool checks itself every `pool.selfCheckMinutes` (default 20, at least 5; editable
in the Pool settings, per project). `PoolSelfCheck` is plain code with no model: running or paused, idle
slots and why, time since the last merge, tasks parked in a row since the last merge, tasks parked since the
last check, and the budget. Each check writes one `SelfCheck` pool event. The Pool page shows the last one in
the live block, and a banner only for a problem. The pool-wide check never changes anything (D-039).

**Expected idle reasons are facts, not warnings (task 1194).** Idle slots held only by dependencies, machine busy,
file overlap, all slots busy, the decision limit, a stopping run or a reached task limit stay in the report
("idle slots 1 of 4 (dependencies, machine busy; 38 waiting)") and raise nothing. The warning stays for "reason not
known", a task with no slot row at two checks in a row, and a run that takes no new tasks while not paused or stopping.
A slot held only by machine busy for an hour or more warns once per stretch, names the CPU or memory limit and links to
`pool.resources.maxCpuPercent` / `maxMemoryPercent` (Settings, Pool, More options). Every warning and problem carries
a target (`Open: task:<id>`, `pipeline`, `pipeline:running`, `settings:pool[:field]`) that the Pool page draws as an
"Open ..." link; the paused-pool warning has none, because the Pool header already has its action.

The same check also looks at every running task and writes task signals, and in this mode the pool master
decides once about a task signal with the verdict problem: see [task signals](task-signals.md).
Automatic re-queue and pause of the whole pool are not built.
