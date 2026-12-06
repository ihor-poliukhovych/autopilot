# 0046. A task has a total budget and a final outcome without a person

## Status

accepted

## Date

2026-12-05

## Context

Task 748. A task had only the role timeout and its retries; the re-check then gave it more attempts. In one week of
pool data 74 tasks were parked three or more times, task 321 ten times: put-back, failure, put-back. Conductor
(conductor-oss/conductor) has `totalTimeoutSeconds`, a budget over all attempts of a task that its docs call the main
guard against poison tasks, and a separate `failureWorkflow` that handles the final failure.

## Decision

- Each task has a budget: `pool.budget.taskRuns` work runs (default 8; implement, retry and research count, triage and
  master runs do not) and `pool.budget.taskHours` hours since its first work run (default 24). Either may be `null`.
  The use is read from `pool_agent_runs`; a fresh budget is a start time in `pool_task_budgets`, so no run is deleted
  and the 24-hour run budget is not touched.
- In an unattended run a used-up task does not run again and the re-check never puts it back. The master chooses its
  final outcome once from a closed list: split into 2 to 5 subtasks, rewrite the task simpler, close it as won't-do
  with a reason, or leave it to a person. Code checks the answer; anything that does not hold, a task source that
  cannot do it, a second choice for the same task, or a subtask split again goes to a person.
- The work branch is cleaned up with `RunLeftovers` before the outcome is applied.
- The outcome is a `budget-end` decision (stored like a put-back, as a marked `failure` row, so older binaries still
  open the workspace) with an undo record. Undo restores the text or reopens the task, closes the subtasks of a split,
  lifts the park and gives the task a fresh budget.
- A full decision window parks the task as `BudgetPending` (Pool group); the re-check decides when there is room.
  New park codes: `Budget`, `BudgetPending`, `BudgetSplit`; none is put back by the re-check as it is.

## Consequences

Good: a poison task costs at most its budget and one master call, then ends without a person. Every outcome can be
undone, and the card shows how much of the budget a task used.

Bad: a long but healthy task can hit the hours budget while it waits in the queue for a day; its first work run starts
the clock, and a person can raise or turn off `taskHours`. A tracker's tasks can only be left to a person, because the
pool cannot write them.

## Alternatives considered

- Count every agent run, triage and master included: a task with many questions would use its budget without ever
  failing.
- Delete the counted runs on undo: the project-wide 24-hour run budget reads the same rows.
- Let the master pick freely, or retry once more: an open answer cannot be checked, and one more try is what the loop
  already did.
