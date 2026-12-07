# 0063. The task hours budget counts active time only

## Status

accepted

## Date

2026-12-07

## Context

ADR 0046 counts `budget.taskHours` from a task's first work run on the wall clock, and ADR 0052 takes off only gate
waits. Time parked for a person, queued behind busy slots or paused for the usage limit used up the budget. Tasks with
one run of 15 to 20 minutes ended on "24 of 24 hours" and were split (task 817).

## Decision

This refines the time rule of ADR 0046. The rest of 0046 stands.

- `taskHours` counts the time a task is active. The pool records the time it is not, per task, in `pool_task_waits`
  with a kind: `gate`, `parked`, `queued`, `held` (the master's decision window) or `usage-limit`. A row without a kind
  is a gate wait. The interval that is still going on is in `pool_task_idle` and ends when the task gets a slot.
- Active time is the wall clock since the first work run without those intervals. When the task has stored run steps
  (`agent_runs`), it is never more than the time those steps took. This covers history from before the intervals were
  recorded.
- Waits from before a fresh budget are not taken off, as before.
- The budget text says both: `active 0.4 of 24 h (wall 96 h)`.
- In Autopilot mode the re-check puts back a task parked with `Budget` or `BudgetPending` for its time alone whose
  active time is under the cap, within the daily cap on put-backs. Categories a person decides stay.

## Consequences

Good: a task is ended for the work it got, and the master does not blame the agent for idle time.

Bad: a task can now stay open for many days of wall time. Time inside a run that no step records (a short wait for the
merge lock or for a held file) does not count when the task has stored steps. A task already split by the old rule is
not joined again, and the earlier budget-end decision of a task that is put back still stands, so its next budget end
goes to a person.

## Alternatives considered

- Sum only the run steps: a task without stored steps would never use any hours.
- Only record the intervals: tasks parked by the old rule would stay over their budget for good.
