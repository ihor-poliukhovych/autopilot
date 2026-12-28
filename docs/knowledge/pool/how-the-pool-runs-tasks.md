---
title: How the pool runs tasks side by side
kind: feature
tags: [pool, gate, integration-branch, triage]
status: current
updated: 2026-12-05
sources: [565, 566, 693, 767, 768]
roles: [triage, implementer, reviewer]
---
# How the pool runs tasks side by side

Up to four agents work at once (`pool.concurrency`). Each task has its own worktree and branch, cut from
the integration branch. This entry is the short picture; the settings are in `docs/POOL.md`, the reasons in
`docs/adr` (ADR 0024, 0026, 0027, 0028).

## One task, start to merge

1. **Triage.** The pool triages queued tasks in the background, but never a task whose depends-on task is
   still in the pool: its code does not exist yet, so triage could only ask to wait (D-024).
2. **Implementer, reviewer.** On the task's own branch.
3. **Catch up.** Before the gate the task merges the current head of the integration branch into its
   branch. A conflict is resolved in place by one implementer run; if that fails the merge is undone (D-023).
   A conflict that only shows at the merge, after the gate passed, leads to a [delta attempt](delta-attempt.md).
4. **Gate.** Builds and tests the base and the branch on clean checkouts. Results are cached by git tree,
   and the branch's result is kept, so the next task's base usually comes from the cache. An acceptance test that
   is failed or not covered gets one fix round on the same branch, even when the gate passed, and the reviewer reports
   it again; only when it is still open after that round does publishing refuse the change (D-097, task 768).
5. **Merge.** Into the integration branch, one merge at a time (a shared lock). When the merged tree is the
   tree the gate checked, the post-merge build is skipped (`pool.integration.verify: changed`), so the lock
   lasts seconds. The slot shows "waiting to merge" while it waits for the lock, then "merging".

## Where a task is: the run model (ADR 0202)

Each attempt at a task is one run in the run model (`Runs/`: `RunStateMachine`, `PipelineRunStore`, tables `pipeline_runs`
and `pipeline_run_events`). The pool moves the run from step to step (triage, build, approve, merge) and ends it as done,
parked, needs a person, stopped, failed or built; a retry is a new run. The Pipeline and Pool pages, a restart and the early
exits read the stored run. Task labels carry no run state: only `depends-on:*`, research, `on-hold`, `blocked`, `release:*`,
`verified:*` and the person-task label are read, and a convention test keeps it so. A task with no run row keeps the old
checks of files and branches.

## When tasks wait for each other

- **depends-on:** a task waits until its dependency is merged; if the dependency fails, it is parked.
- **Files:** by default never (`pool.overlap: off`). `serial-list` with `serialPaths` is only for files that
  clash without a text conflict, such as numbered migrations. `strict` (ADR 0237) is the task analyzer: overlapping
  tasks wait for running and for published-but-unmerged tasks, free tasks start unblocking first, then small, then
  queue order, and the Pool page shows the plan (order, waves, wait reasons). Recomputed after each merge and triage.
- **Slots:** a free slot gets the lowest slot number.

## Run for a task group

"Run pool for this group" shows a read-only summary; Confirm adds the group's open descendant tasks and starts the
pool (`PoolOperations.RunGroup`). The run is started with `--integration-branch`, the name from
`IntegrationService.GroupBranchName` (`integration/<date>-group-<id>`); `EnsureBranchAsync` uses it only when it
creates the branch, a stored branch always wins, and the summary shows that same name.

## Big tasks

A task that is too big runs as a plan of vertical slices on one branch, not as new items (D-025, task 565).
A slice goes through every layer it needs and builds and passes on its own; layers are not slices.
"Too big" means past the gate's size limits of one round, which triage gets in its prompt. A change within them runs
in one round however big the pull request is, because every slice costs its own agent run and test run (D-097).

## Three causes of parking that are prevented (task 622)

- **Work already on the branch.** A slice where the implementer changes nothing passes when the branch already holds a
  "not finished" commit of that slice (or the run continues a kept branch) and the slice's build and tests pass. No changes
  and no earlier commits is still a failure ("the implementer made no changes").
- **A slice with nothing left to do (task 693, D-079).** When the implementer changes nothing, it may answer
  `alreadyDone` with a reason and evidence (file and line). Code re-checks that each file exists in the worktree
  (not outside it, not in `.git`) and has the line; the slice's build and tests have already passed. Then the slice is
  done without changes: an empty commit carries the slice marker and "Already done by an earlier slice", the run log and
  the task history say so, and the plan goes on, also from the last slice to the gate. Without a claim, or with evidence
  that does not check out, the slice fails as before, and the park reason now holds the implementer's own reason.
- **Run output in the commit.** `TestResults/`, `*.trx`, `coverage*` and `*.log` are added to `info/exclude` when a
  worktree is made (`GitClient.ExcludeRunOutputAsync`), and every commit of a run unstages files of those kinds. The
  implementer prompt says to write run output to the system temp folder.
- **A file wrongly taken as person-only.** The implementer prompt lists the paths the tool policy blocks and says every
  other path of the task's Paths may be written. A task whose Paths include a blocked path is asked about at the start of
  triage ("needs a person for <path>") without an agent run, instead of failing twice.

## Failed tests get one more run

When the merge gate's full test run fails on 10 tests or fewer, it runs just those tests once more, alone.
If they pass, the branch is green and the gate log names them as flaky. Under the load of four agents,
tests that depend on timing failed on good branches and parked them (D-029).

The tests after each slice and in the green-test step follow the same rule (D-061). The run log names the
flaky tests, and `slice-N-test-flaky.txt` (or `green-test-test-flaky.txt`) in the run folder keeps the output.

## Tests do not count toward the size limits

The gate's limits on files and lines count only files outside the test paths. A change can add any number of
tests (D-034).

## One base run for tasks with the same base

When several tasks reach the merge gate with the same base at the same time, one builds and tests the base
and the others wait for its result (D-035). Before, each ran the full suite on it next to the others.

## Retries survive a restart

A failed attempt that uses up a retry is counted in the workspace, so restarting the pool gives a task no
fresh retries. When the gate rejects a change, its message lists each finding and what the reviewer asked
for, and the pool master writes its notes for the next attempt from that (D-037).

## Run pool and pauses

With a person pause the Run button reads "Resume and run" and sends `resume: true`; the server lifts the pause and
starts. With a usage-limit pause, Run is disabled until the reset time, with "Paused until hh:mm: reason" next to it.
`runPoolButton(count, pause, now)` in `poolrun.js`; `RunNow(scope, limit, resume)` (D-049).

## What the parallel runs share

- **`.git/config`.** All worktrees share it. On Windows each new worktree needs `core.longpaths`; Autopilot
  writes it only when it is not on yet, because four runs writing it every time raced for `.git/config.lock`
  and a task failed before it started (bug #578).
- **The integration branch.** Only the pool moves it. It merges and checks on a detached checkout and moves
  the branch only after the check passed (D-059). A branch moved by hand during the check is not
  overwritten: that task ends as interrupted. While a folder has the branch checked out, the pool refuses to
  merge. A new integration branch (also the one of a group run) starts from `origin/<base>` when the
  local base branch is only behind it (D-094), so the tasks never build on old code.
- **Carry into a new integration branch (ADR 0048, issue #207).** When a new branch is created (after
  `pool integration new`, or by a group run), each task branch recorded in `pool_integration_merges` for an earlier
  branch whose commit is not in the base branch is merged into it with the usual merge and check, oldest first, and
  recorded under the new branch. A conflict, a failed check or a missing task branch puts the task back in the pool
  with a note. `pool run` prints the carried and the put-back tasks (`IntegrationService.LastCarry`). A carry stopped
  partway (Ctrl+C, Pause now) is finished by the next run: the branch stays carry-pending
  (`pool_integration_carry_pending`) until the whole carry ended.
- **`pool integration new` during a run (ADR 0291, issue #929).** The running pool does not park a task for a missing
  branch. `IntegrationService.MergeAsync` creates the new branch through `EnsureBranchAsync` (with the carry) when none
  is stored, and merges the task into it. `AutopilotPipeline.BaseBranchNow` makes tasks started after that use the new
  branch as their base; running tasks catch up from it. The carried and put-back tasks are in the `IntegrationSwitch`
  pool event (`IntegrationResult.SwitchNotes`).
- **A task put back during a run.** The running pool reads the queue every cycle. A task this run already
  finished or parked runs again when it is back in the queue with a newer time (`pool unpark`, `pool add`),
  unless it is parked again. Before 6 Dec 2026 only the master's put-backs did this, and task 769 waited for
  a restart after a person unparked it.
- **Triage of a task that already has work.** Triage reads the base branch, except for one task whose branch
  `autopilot/<id>` has commits the base lacks: then it reads that branch and the prompt lists the files the branch
  changed against the merge base. Before 6 Dec 2026 triage of task 769 said "actions.md does not exist yet" while
  the task branch already had it.
