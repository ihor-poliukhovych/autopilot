# 0063. In Autopilot mode the master closes the junk the weekly check finds

## Status

accepted

## Date

2026-12-06

## Context

The weekly schedule `stale-triage` comments on tasks with `Weekly check: <group>`, where the group is `split`, `done`,
`duplicate`, `blocked`, `stale-draft` or `keep`. A scheduled run cannot close a task (ADR 0055), so a person had to close
the junk by hand. ADR 0059 already lets the master decide the process-improvement question and add the task to the pool.

## Decision

- In Autopilot mode `WeeklyCheckReview` runs after each parked re-check, next to `ProcessImprovementReview`. It acts on
  the groups `split`, `done` and `duplicate` only. `blocked`, `stale-draft` and `keep` get no action.
- Code collects the evidence: a split task has child tasks, the commit the check names is in main, the other task of a
  duplicate is open. Without evidence the task is kept and a comment says why; no master run is used. With evidence one
  master run confirms (close or keep), and the task is closed with a comment.
- Never a task with the label `person`, one in the pool or running, or one whose `autopilot/<id>` branch is not merged (a
  pull request may be open; the code has no pull request lookup).
- One `weekly-check` decision per task with a reason. Undo reopens the task, and the task is not decided again. Master runs
  count against `PoolDecisionLimit` and the budget.

## Consequences

Good: the weekly junk closes by itself, with a reason and a one-click undo.

Bad: a wrong confirmation closes a task until a person undoes it. The open-PR guard is a branch check, not a real lookup.

## Alternatives considered

- Let the scheduled run close tasks: it would widen ADR 0055's list of allowed commands.
- Trust the group word without evidence: the check is an agent's comment and can be wrong.
