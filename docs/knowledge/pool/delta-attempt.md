---
title: Delta attempt, a small change on top of a head that passed the gate
kind: feature
tags: [pool, pipeline, merge-conflict, review, gate, triage, evidence]
status: current
updated: 2026-12-06
sources: [792, 703]
roles: [triage, implementer, reviewer]
---
# Delta attempt

A head that passed review and the gate keeps that result. A small change after it (a conflict at the merge into the
integration branch, or a small edit of the task text by a person) is a run on top of that head whose reviewer reads
only the new part (ADR 0056, D-110). Before, the pool wrote the conflict into the task text, which made the triage
stale and restarted the whole flow (task 703).

## How it works

- **The gated record.** `GateStep` calls `SaveGatedAsync` when the gate passes with an approving review. It writes
  `gated.json` (`GatedRecord` in `src/Autopilot.Core/Pipeline/GatedRecord.cs`): text hash, title and body, gated head,
  self-review, `Approved` (one `ApprovedRound` per approved review, with its head and, for a delta round, `Since` and
  `Files`). `PipelinePoolTasks.IntegrateAsync` deletes it after a merge or a failed check after the merge, and keeps
  it when there is no integration branch.
- **The note of a conflict.** `IntegrateAsync` calls `NoteConflictAsync`: when the conflicting branch is at the gated
  head, the record gets `Reason` (`merge-conflict`, the files, the branch). `PoolRunner` keeps the branch as
  `-attempt-N` (`PrepareRetryAsync`) and writes the `DeltaAttempt` pool event with the files. It does not call
  `AnswerAsync`, so the task text, its hash and its triage are unchanged.
- **Is this run a delta attempt?** `AutopilotPipeline.DeltaOfAsync`, in `ImplementAsync`: a record with a reason, all
  earlier rounds approvals, and the gated head an ancestor of (or equal to) the latest kept attempt branch. The
  reason is the record's own when the text hash is the same; it is `text-edit` when the stored triage has
  `SameScopeAs` equal to the record's hash. In every other case the record is deleted and the run is an ordinary one.
- **The run.** It is the continued attempt of `CreateWorktreeAsync` (also with `pool.retry.continue: false`): start
  on the kept branch, merge the base, `ResolveConflictsAsync` on a conflict. When the kept branch ends at the gated
  head and nothing else is open, `ImplementAsync` makes a checkpoint that says "implemented", so the implementer step
  is skipped. With open points (a failed check after the merge, findings of an earlier delta attempt, the text-edit
  note) the implementer gets the retry prompt with `RetryContinuation.ApprovedHead`.
- **The review.** `ReviewAsync` gets `run.Delta`. `DeltaScopeAsync` picks the files: changed since the gated head and
  (changed against the base, or a conflict file). The prompt is `PromptLibrary.DeltaReviewerPrompt` with
  `GitClient.GetDiffAsync(gated, head, files)`. The acceptance test statuses of the earlier review are kept unless the
  delta review gives its own (`MergeAcceptance`). No file: no reviewer, the earlier approval is the verdict.
- **The gate and the evidence.** `Evidence.Delta` (`DeltaEvidence`: gated head, reason, earlier rounds, what was
  read). `MergeGate.ReviewFinding(Evidence)` needs the current verdict and, for a delta review, every earlier round
  to be an approval. `LocalPublisher` writes the section "Review rounds" into `PULL_REQUEST.md`.
- **A text edit.** `TriageOneAsync` adds `PromptLibrary.GatedTextSection` when a record exists for another text hash,
  and reads `sameScope` from the answer. Code stores `SameScopeAs` only for an agent-ready result.

## Traps

- The reviewer never gets `git diff <gated> <head>` without the file limit: after a moved integration branch it holds
  every other task's work.
- A conflict file that equals the gated head and differs from the base means the resolution dropped the other tasks'
  change. `DeltaScopeAsync` then asks for the review of the whole change, as it does for a risk path or a protected path.
- The record is not the checkpoint. The checkpoint is rewritten by every attempt and deleted at each verdict; the
  record lives from one passed gate to the merge (or to the next passed gate, which replaces it).
- A delta attempt reviews again after a stop, even when the checkpoint holds a finished review: what the review read
  is evidence and is not in the checkpoint.
- A conflict the agent does not resolve starts clean, as before; `ImplementAsync` then deletes the record.
- The catch-up merge right before the gate can still resolve a conflict after the review; no reviewer reads that,
  as before ADR 0056.
- A rejected delta attempt keeps the record: the next attempt is again a delta on the same gated head, and it can
  start from the last green commit, which is the gated head.
- The first conflict uses no retry, a second one does (`mergeConflict` policy); each attempt reserves one run of the
  task's budget.

## Tests

`tests/Autopilot.Core.Tests/Pool/DeltaAttemptTests.cs` (the case of task 703 in a temp repository, the limits, the
text edit), `MergeGateTests` (the review rule), `PoolOverlapModeTests` (no text is written, the event).
