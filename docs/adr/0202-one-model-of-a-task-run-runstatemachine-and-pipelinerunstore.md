# 0202. One model of a task run: RunStateMachine and PipelineRunStore

## Status

accepted

## Date

2026-12-16

## Context

Issue #603. What a task run is doing is today worked out in several places from different evidence: the checkpoint and
gate files of the run folder, the branch names (`GatedEarlierAsync`, `FinishedEarlierAsync`, `IntegratedAsync`), the
`pool_status` slot, and labels on the tracker item. The pages and the pool read different evidence, so they disagree: a
stopped run shows as running, a retry shows the old run. `Runs/RunStateMachine` and `Runs/PipelineRunStore` (task 576)
already model a run, but only the unused `Runs/*Step` classes write them, and they know seven states, none of them a step
of the pool.

## Decision

`RunStateMachine` and `PipelineRunStore` are the one model of a task run. This record sets the model; later slices of
#603 move the readers and the pool over to it.

- One `pipeline_runs` row per attempt at a task. A retry, or the next pool pick of the task, is a new row; the row stores
  the task's attempt number, the pool run that did it (`pool_run_id`, the value `agent_runs.pipeline_run_id` holds) and
  why the attempt ended (`ended_reason`). Migration 042 (a code step, so it can run again over a database put back to an older version) adds the columns and the index `(project_key, task_id, created_at)`.
- Every change of step or status goes through `RunStateMachine.Move` and appends a `pipeline_run_events` row. The store
  throws `IllegalTransitionException` for a move the table refuses. Pool code does not throw: it writes the refused move
  as a note on the run's event log and goes on.
- Run-folder files (`checkpoint.json`, `gate.json`, markers) are the payload and evidence of a step, not its state.
- Labels carry no run state.
- The task lock stays the lease of ADR 0193 (`task_locks`). `pipeline_run_leases` is not used by the pool and goes in a
  later slice.
- `PoolRunStateMachine` stays the model of a whole pool run, not of a task run.
- `RunState` gains the steps of the pool: `Researching`, `Approving` (reviewers and gate), `WaitingToMerge`, `Merging`,
  and the ends `Parked`, `Stopped` and `Done`. `Failed`, `Stopped`, `Done` and `Built` are terminal. `Parked` and
  `NeedsHuman` end the attempt: the next pool pick starts a new run. `NextStep` gains `Research`, `Approve` and `Merge`.
  The move table is a dictionary in `RunStateMachine`, tested move by move.
- The pool writes the model from two places only: `PoolRunner.ReportStage` maps each stage of the slot to a state, and one
  exit helper maps each outcome of `WorkOnceAsync` to the state the run ends in. A failing write never stops the task.

In this first slice the pool only writes the model, next to its own state. Nothing reads it, so users see no change.

## Consequences

Good: every pool attempt leaves a run with its steps and its end, in one table, for the pages to read in the next slice.
A retry no longer overwrites the history of the attempt before it.

Bad: until the readers move over, the model is a second record of what the pool already knows, and the two can disagree.
An attempt that dies without ending (a killed process) leaves its run in a non-terminal state.

## Alternatives considered

Keep deriving state from files and branches and fix each page: that is the cause of the disagreement. Add a second, pool
only run table: it would leave `RunStateMachine` unused and split the model in two.
