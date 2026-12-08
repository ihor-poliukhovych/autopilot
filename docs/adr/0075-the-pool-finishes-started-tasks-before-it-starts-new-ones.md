# 0075. The pool finishes started tasks before it starts new ones

## Status

accepted

## Date

2026-12-07

## Context

The pool took its queued tasks strictly in pool-list order. A task whose run was stopped in the middle of its
pipeline (a pause, a usage limit, a run that died) kept its saved work: a checkpoint, its task branch, earlier
attempts. It then waited behind tasks that had only been triaged, and a person had to move it up by hand
(`autopilot pool move`) to have it finished. Half-done work ages: its branch drifts from the base and its conflicts
grow, and the person waits longest for the tasks that already cost the most.

## Decision

When a slot is free, the pool looks first at the queued tasks whose pipeline has started, in their pool-list order,
then at the other tasks, in their pool-list order.

A task **has started** when the pool's own records say so, in the workspace database:

- `pool_agent_runs` holds an agent run of kind `implement`, `retry` or `research` for it (a step after triage ran),
  or
- its row in `pool_status` has the state `interrupted` (a run died while it held the task).

Triage and master runs do not count: they happen to tasks that have not started. The files a run leaves (the
checkpoint, the task branch) are not read: the database is the one source, it is cheap to read at every turn of
the run loop, and every run that leaves such files has counted an implement or research run first.

The order changes only which task is looked at first. Each task is still checked as before: a dependency
(`depends-on`) that is not done keeps it waiting, a running task that shares files with it under `pool.overlap` and
`pool.serialPaths` keeps it waiting, a parked task is not in the queue, and a person pause starts nothing. A started
task that waits leaves its slot to the next task in run order.

`autopilot pool list` and the Pool page show the queue in this run order and mark the started tasks. The number
`pool list` prints is still the task's place in the pool list, the place `pool move` changes.

## Consequences

Good: interrupted work is finished first without a person reordering the queue, so the pool's branches stay
fewer and younger. What the Pool page and `pool list` show is the order the pool runs.

Bad: `pool move` can no longer put an untouched task before a started one; to run it first, a person removes the
started task from the pool or parks it. A task with an old implement run that was put back into the pool also
counts as started, even when its saved work was thrown away.

## Alternatives considered

- Reading the checkpoint file and the task branch to decide: closer to "has saved work", but it reads the file
  system and git at every turn of the run loop, and a branch can outlive the work it held.
- A setting to switch the order off: no one asked for the old order, and every setting is one more thing to read.
- Moving started tasks to the top of the stored pool list: it would rewrite the order a person chose, and the
  order would be lost when the task finished.
