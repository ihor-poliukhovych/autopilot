---
title: Continuing after a conflict or a stopped slice review
kind: feature
tags: [pool, restart, merge-conflict, slices, review]
status: current
updated: 2026-12-07
sources: [pool-restarts-2026-12-01]
roles: [implementer, reviewer]
---
# Continuing after a conflict or a stopped slice review

On 1 Dec 2026 two pool restarts lost work: a task with 6 of 6 slices committed started again from slice 1 because
one file conflicted with the moved base, and a task went to its next slice while the fix of a slice review was
unfinished (D-065).

- **Conflict.** The same resolver as before the gate runs on the kept branch. Agent that cannot run (limit,
  sign-in): the attempt fails, the branch it made is deleted, `<branch>-attempt-N` and the checkpoint stay.
  Failed build after a resolved conflict: a retry finding, never a clean start, because the kept work may
  have been unfinished. Tests are not run there: the gate runs them on the same tree (ADR 0069).
- **Slice review.** The slice marker is committed before the review, so the open review is in the checkpoint
  (`RunCheckpoint.SliceReview`). It is cleared when the reviewer approves, the fix is kept or undone, or the next
  slice is committed.

## Where an attempt starts (ADR 0086, task 793)

The run model decides whether an attempt continues or starts new (ADR 0202): a stopped run whose checkpoint matches the task
text is continued, any other end starts a new run. The rules below say where the new attempt's branch starts.

Task 685 (3 to 6 Dec 2026) kept continuing an old 13-file branch after the pool master had rewritten it as a docs-only
task. Four rules came out of it.

- **A rewrite starts from base.** `PipelinePoolTasks.RewriteAsync` writes `fresh-start.txt` in the run folder
  (`FreshStart`). The next attempt with a different checkpoint text hash creates its branch from the base commit; the
  `-attempt-N` branches stay unchanged as a reference and the run log says so. The marker is used once. A delta attempt
  ([delta-attempt.md](delta-attempt.md)) still continues the kept branch.
- **Foreign files rebuild the branch.** Before the base is merged into a kept branch, its diff against the merge base is
  checked against the task's paths (`Paths:` line, else triage `writePaths`). A file outside them: no merge; the branch is
  rebuilt from base with only the allowed files' changes, and the log names the dropped files
  (`RebuildWithoutOutsideFilesAsync`).
  The task's own Spec mockup, `docs/design/task-<id>-mockup.html` for this id only, is always kept (task 856).
- **A red base is not an attempt.** A failed post-merge test run (`CheckAfterMergeAsync`) whose failed tests match no
  touched file is run once on a clean base worktree (`<id>-base-check`). The same failure there parks the task with
  `ParkCode.BaseRed`; otherwise the failure counts as before. The match is by name and only reads `Failed <name>` lines.
- **A usage limit uses no run.** `PoolRunner` releases the reserved run (`PoolStateStore.ReleaseAgentRun`) and pauses to
  the reset time; no failure is counted.

## Traps

- A `Rejected` result deletes the checkpoint. Anything open must also be in `REJECTED.md` under
  "## Reviewer findings" or "## Findings", which the next attempt reads.
- `REJECTED.md` is deleted only after the worktree is ready, so that a run stopped while resolving keeps it.
