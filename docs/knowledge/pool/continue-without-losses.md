---
title: Continuing after a conflict or a stopped slice review
kind: feature
tags: [pool, restart, merge-conflict, slices, review]
status: current
updated: 2026-12-01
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

## Traps

- A `Rejected` result deletes the checkpoint. Anything open must also be in `REJECTED.md` under
  "## Reviewer findings" or "## Findings", which the next attempt reads.
- `REJECTED.md` is deleted only after the worktree is ready, so that a run stopped while resolving keeps it.
