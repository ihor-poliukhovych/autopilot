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
- The task lock stays the lease of ADR 0193 (`task_locks`). `pipeline_run_leases` was not used by the pool and was dropped in
  migration 043 (slice 5).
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

## Amendment (slice 4 of #603): early exits, park and stop

- A park ends the attempt as `Parked` and `ended_reason` is the park code (`ParkCode`); the message is a note on the move.
  A person's retry, or the re-check putting the task back, starts the next attempt as a new run.
- Pause now, Ctrl+C, a budget end and an infrastructure pause end the attempt as `Stopped`. Stopped by a person is not
  failed, so the next pick continues that run when its checkpoint was made for the task's present text (the text hash
  matches); the run goes back to the state it was stopped in (`PipelineRunStore.Resume`, the one move out of a terminal
  state, logged as an event). When the checkpoint is missing or the text changed, a new run starts and the stopped one
  stays as history.
- The early exits read the stored run first. `FinishedEarlierAsync` runs only for a run that can have reached the merge,
  and the merge-only pass (`GatedEarlierAsync`) only for a run waiting to merge, stopped, or parked with the
  merge-waiting code. Their evidence (checkpoint, gated head, branches) is the payload they return. A task with no run
  row keeps every file and branch check. `IntegratedAsync` stays a check of git, since only the branch knows what it holds.
  The checkpoint of a run that is done is discarded.
- Failure counting (`pool_task_failures`) stays as it is.

## Amendment (slice 5 of #603): labels carry no run state, the second lease model is gone

- No code that decides run state reads a task label that says where a run is. The labels the pool and the pages still read
  choose the kind of work or are a person's input: `depends-on:*`, research, consolidation, the person-task label
  (`PersonTasks.HasLabel`), `on-hold`, `blocked`, `release:*` and `verified:dev|prod`. A convention test
  (`LabelsCarryNoRunStateTests`) fails when a line in `Pool/`, `Runs/` or the run-state code of the web pages reads another
  label. The triage verdict comes from `TriageStore`, not from the `needs-human` label.
- The lease API of `PipelineRunStore` (`TryTakeLease`, `Heartbeat`, `ReleaseLease`, `GetLease`, `IsStalled`, `StalledRuns`)
  and the table `pipeline_run_leases` are removed (migration 043). The lock of a task stays `task_locks` (ADR 0193).
- The fallbacks stay: a task with no run row (all its work was done before the run model) and a run that ended its attempt
  as done, parked, needs a person or built keep the state derived from files, branches and tracker facts, and each has a test.
  `IntegratedAsync` stays a check of git.

## Amendment (#695): the Runs step classes are gone

The unused `Runs/TriageReadStep`, `TriageDecideStep`, `TriageCommentStep`, `BuildBranchStep` and `BuildBugRedTestStep` were
deleted with their tests. The step handlers in `src/Autopilot.Core/Pool/Steps/` are the one implementation of a step; they
are internal types (`PoolRunner.ResearchStep`, `TriageStep`, `BuildStep`, `MergeStep`) with a unit test each. The old
classes' own rules were never used by the pool and are not carried over: the hold tags (`on-hold`, `blocked`) are read
where the pool already reads them, and the red test for a bug stays the pipeline's `RedTestStep`.

