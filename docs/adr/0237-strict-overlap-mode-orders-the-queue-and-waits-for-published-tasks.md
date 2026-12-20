# 0237. Strict overlap mode orders the queue, waits for published tasks and shows the plan

## Status

accepted

## Date

2026-12-20

## Context

Issue 784, task 1149. The pool starts tasks in queue order and does not look at what they change, so tasks on the same
files run together and their pull requests conflict. ADR 0026 chose not to make tasks wait for each other's files and
left `pool.overlap: strict` as an opt-in that only waits for running tasks.

## Decision

- ADR 0026 stands: `pool.overlap` stays `off` by default. Nothing changes for `off` or `serial-list`.
- With `strict`, a pool task analyzer (`PoolPlanner`) works on the expected paths of each queued task (a `Paths:` line,
  else triage's `writePaths`, else the project's writable paths) and its depends-on links.
- A task also waits for a task that is published but not yet merged and whose paths overlap, and starts when that task
  is merged (or closed). The wait reason names the file: "shares files with task A (both change PoolTasks.cs)".
- The free tasks are ordered: tasks already started first (ADR 0075), then tasks other queued tasks depend on, then
  smaller tasks (fewer expected paths; a glob counts more than a file; unknown paths count most), then queue order.
- The plan is recomputed on every pass of the pool loop, so after each merge and each triage. It holds the order, the
  waves of tasks that can run together and each waiting task's reason. It is stored per project in the workspace settings
  (`pool.plan.<project>`) and returned by the Pool status API as `plan` (null unless `strict`); the Pool page shows it.
- A task's expected paths stay visible and editable on the task, as before.

## Consequences

Good: tasks on the same files no longer run in parallel in `strict`, and the person sees why. Bad: less parallelism, and
a wrong triage guess (or the project's writable paths as a stand-in) serializes more than needed.

## Alternatives considered

- Make the analyzer the default: rejected, ADR 0026's reasons stand; it is opt-in.
- A new mode name: rejected, `strict` already means "wait whenever the paths overlap".
