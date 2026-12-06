# 0051. A merge that finds the integration branch checked out is not a failure of the task

## Status

accepted

## Date

2026-12-06

## Context

The pool merges a task branch into the integration branch on a detached checkout and then moves the branch. It refuses
when the integration branch is checked out in another folder, because the files in that folder would no longer match
the branch. On 6 December 2026 a person had opened `integration/20261205-group-767` in a worktree of their own for a
manual merge. Task 762 passed review and the gate and was published, and then its merge step stopped with "The
integration branch ... is checked out in ...". The error was an ordinary exception, so the pool parked the task as
interrupted, recorded the run as failed and left it for a person. The next start ran implement, review and gate again
and used another of the task's 8 budgeted runs (ADR 0046), although nothing was wrong with the task. The cause was
only found at the merge step, after about an hour of work.

## Decision

A checked-out integration branch is a state of the machine, reported early and never counted against a task.

- **Preflight.** `IntegrationService.EnsureBranchAsync`, which `autopilot pool run` calls before it starts a task,
  throws `IntegrationBranchBusyException` when the branch is checked out in a folder that is not one of the pool's own
  merge checkouts. The command prints the sentence of the merge error (branch and folder) and starts nothing.
  `autopilot doctor` has an `integration branch` line that is FAIL in the same case.
- **The merge.** The merge step throws the same typed exception. The pool parks the task with the new park code
  `MergeWaiting`: no failure is counted, the run is recorded as published, and the checkpoint of the run keeps the
  gated head and the name of the task branch (`RunCheckpoint.MergeWaiting`).
- **Merge-only retry.** `MergeWaiting` is an infrastructure park the re-check puts back after each park, like a held
  lock (ADR 0037); a person can put it back too. The next pass asks `IPoolTasks.GatedEarlierAsync` first. When the task
  text is the same and the task branch still points at the gated head, the pool goes straight to the merge step: no
  triage, implement, review or gate, no agent run reserved, and a used-up task budget does not end the task. The merge
  itself is the existing one: it builds and tests the result when the integration branch moved, and a conflict sends
  the task back as before. In any other case the task runs as usual.
- **Rule for people.** `CONTRIBUTING.md` says never to check out an integration or pool branch in a folder of your
  own, and gives the commands for a manual merge on a detached worktree.

## Consequences

Good: the mistake is reported in the first second of a pool run and in doctor. A task that already passed the gate
keeps that result, costs no second run and is not shown as failed.

Bad: there is one more park code and one more field in the checkpoint. A detached checkout a person leaves behind is
not detected, and neither is a branch checked out in the project folder itself (the merge check never looked there).
Outside Autopilot mode nothing puts the task back on its own; a person does, and the pass still only merges.

## Alternatives considered

- Wait inside the merge step until the folder is free: it holds a pool slot and the shared merge lock for as long as
  a person needs, and a stopped pool loses the wait.
- Reuse the `TransientLock` park code: the re-check could not tell a waiting merge from a held lock, and would end a
  task whose budget is used up although no agent has to run.
- Move the branch anyway (`update-ref` does not refuse): the person's folder would silently show old files as changes.
- Switch the person's folder to a detached head from the pool: the pool does not change folders it did not create.
