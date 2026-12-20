---
title: A restart continues the work
kind: feature
tags: [pool, restart, resume, claude-session, integration-branch]
status: current
updated: 2026-12-01
sources: [355]
roles: [triage, implementer, reviewer]
---
# A restart continues the work

A pool that stops (pause, Ctrl+C, kill, reboot) goes on with its tasks instead of starting them again
(D-059). What a person does, and what is kept per stage: `docs/POOL.md`, "Restarting the pool or the site".

## How it works

- **Run.** The stored run of the task (ADR 0202, `pipeline_runs`) says where the restart continues. A run that was stopped
  is continued at its step; a run that ended any other way starts a new one. A task with no run row keeps the checks of
  files and branches. No label says where a run is.
- **Edits.** `GitClient.SaveUnfinishedWorkAsync` commits them: from `AutopilotPipeline` on cancel, error or a
  failed implementer run, and from `RunLeftovers` before it removes a dead run's worktree.
- **Checkpoint.** `RunCheckpoint` (`checkpoint.json` in the task's run folder). Finished steps are skipped only
  when the kept branch is at the exact head they finished on. The pool deletes it after the merge step.
- **Session.** `AgentRunRequest.SessionId` and `ResumeSession`. The id is stored before the agent starts.
  A resume that fails before its first turn, and not on a limit or sign-in, starts a new session.
- **Merge.** Made on a detached checkout; `update-ref` moves the branch after the check.
  `IPoolTasks.FinishedEarlierAsync` closes a task whose gated head is already on the branch.
- **UI.** `autopilot ui restart` uses `SingleProcessKiller`: a pool or job started from the UI is its child
  process.

- **Conflict with the base.** `CreateWorktreeAsync` has `ResolveConflictsAsync` (also used before the gate) resolve
  it and `CheckAfterMergeAsync` run the build (the tests are left to the gate, ADR 0069). See [Continuing after a conflict or a stopped slice
  review](continue-without-losses.md).

## A task already merged is not run again (task 861)

A task stays open after its merge into the integration branch, so a re-check, a master decision, a budget end or a
person can queue it again. `IPoolTasks.IntegratedAsync` (`IntegrationService.BranchHoldingTaskAsync`) answers this
without a checkpoint: a merge recorded for the active branch whose commit is still on it, or `chore: merge task <id>`
among the commits the branch has beyond its base. The pool then runs no triage, implementer or gate, ends the task as
done and writes one history line. `PoolParkedRecheck` never puts such a park back. A merge into an earlier integration
branch alone does not count. More work on a merged task needs a new task, or a rework run (`implement --rework-file`).

## Traps

- A new step that lets an agent write must leave its edits committed, or save them on every way out.
- A new way to reject a change must drop the checkpoint (`ImplementAsync` does it for a `Rejected` result),
  or the next attempt skips the implementer.
- Claude Code 2.1.332: without `--no-session-persistence` a killed `-p` run resumes with `--resume <id>`;
  an unknown id exits with code 1 and "No conversation found with session ID".
- The Update helper script still kills the UI's whole process tree (it must free the program files).
