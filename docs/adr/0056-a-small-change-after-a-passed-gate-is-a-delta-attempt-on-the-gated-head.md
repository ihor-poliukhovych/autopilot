# 0056. A small change after a passed gate is a delta attempt on the gated head

## Status

accepted

## Date

2026-12-06

## Context

On 6 December 2026 task 703 passed review and the gate at 15:17:05 UTC. A minute earlier the integration branch had
moved, so the pool's merge of the task conflicted in one file. The pool wrote the reason into the task text ("The
earlier attempt conflicted with the integration branch in ... Start again on the current head ..."). The stored
triage and the run checkpoint both count only for the hash of the task text, so the changed text made both stale:
the task was triaged again, the implementer ran in full, the reviewer read the whole diff and the gate ran in full,
although the requirements had not changed and the code was approved. `PipelinePoolTasks.IntegrateAsync` also deleted
the checkpoint after the conflicting merge, so nothing recorded that the head had passed the gate.

Most of what a cheaper path needs was already there: a kept `-attempt-N` branch, a new attempt that starts from it and
merges the base branch, and the conflicts step that asks the implementer to resolve only the conflicting files.

## Decision

A head that passed the gate keeps that result, and a small change after it is a **delta attempt**: a run on top of the
gated head whose review reads only the new part.

- **The gated record.** When the gate passes with an approving review, the pipeline writes `gated.json` into the run
  folder: the hash and text of the task, the gated head, the self-review, and the approved review rounds (each with the
  head it read and, for a delta round, the files). It is removed when the task is merged, and dropped when a new
  attempt cannot use it. The run checkpoint keeps its meaning (unfinished work only).
- **A merge conflict is not a change of the task.** The pool no longer writes the conflict into the task text. The
  merge step writes the reason (`merge-conflict`, the files, the branch) into `gated.json`, and the pool writes a
  `DeltaAttempt` event. The text, its hash and its triage stay as they are, so no triage runs.
- **The delta attempt.** A new attempt is a delta attempt when `gated.json` names a reason, its approved rounds are all
  approvals, the gated head is an ancestor of (or is) the latest kept attempt branch, and the task text is the gated
  one (or triage tied the new text to it, see below). It uses the existing path of a continued attempt: start on the
  kept branch, merge the base (in a pool, the integration branch), and when that conflicts run the existing conflicts
  step, whose prompt names the conflicting files and now adds that the earlier part is approved. On the first delta
  attempt after a conflict the implementer step does not run again; a failed build or test after the merge, or the
  findings of an earlier delta attempt, give it a round on the same branch whose prompt says that the earlier part is
  approved and lists only what is left.
- **The delta review.** The reviewer gets `git diff <gated head> <head>` limited to the delta files: the files that
  conflicted, and every file that differs both from the gated head and from the merged base (so a file other tasks
  changed and this task never touched is left out). The prompt says what was approved before and why there is a new
  part, and does not ask for a verdict on the acceptance tests; their statuses come from the earlier review unless the
  delta review gives its own. An empty delta starts no reviewer: the earlier approval covers the head.
- **Limits, in code.** No `gated.json` reason, an earlier round that is not an approval, or a kept branch that does not
  contain the gated head: the full flow. A delta file that matches a risk path or a protected path: the reviewer reads
  the whole change with the usual prompt, and the evidence says so. The same when a conflicting file is unchanged since
  the gated head but differs from the base: the conflict was resolved by dropping what the other tasks changed, which
  the part since the gated head cannot show. A conflict the agent does not resolve starts clean, as before, and drops
  the delta. The delta attempt goes through the same reservation as any retry, so it is one run
  of the task's budget (ADR 0046); the first conflict still uses no retry, a second one does.
- **The gate.** It runs on the new head as before. `Evidence` gets `delta`: the gated head, the reason, the earlier
  approved rounds and what the delta review read. The `evidence.review` rule needs the current verdict to be an
  approval, as before, and for a delta review also every earlier round to be one. No other rule changes.
  `evidence.json` and `PULL_REQUEST.md` ("Review rounds") name each round, its head and what it read.
- **A person's edit of the task text after a passed gate.** Triage of the new text is shown the gated text and answers
  `sameScope`. Code stores the answer with the hash of the gated text (`TriageResult.SameScopeAs`). When it matches the
  gated record, the attempt is a delta attempt with the reason `text-edit`: the implementer is told that the earlier
  part is approved and to change only what the edit asks, and the reviewer reads the delta. Otherwise the gated record
  is dropped and the flow is the full one, as today.

## Consequences

Good: a conflict at the merge costs one conflicts run, a review of a few files and the gate, not a triage, a full
implementer run and a review of everything. The task text holds only what people and the master wrote about the task.
The approval of the earlier part is kept as evidence instead of being thrown away with the checkpoint.

Bad: one more file in the run folder, and the review evidence now has a history that readers of `evidence.json` must
know about. The delta review trusts the earlier approval for files the delta did not touch; a merge that breaks them
without a textual change is caught only by the gate's build and tests. A resolution made by the catch-up merge right
before the gate is still not read by a reviewer, as before this decision. The triage schema has one more field.

## Alternatives considered

- Keep the sentence in the task text and leave it out of the hash: the hash would no longer say what triage read, and
  every reader of the text would still see a note that is about a run, not about the task.
- Show the reviewer `git diff <gated head> <head>` without a file limit: after a moved integration branch that diff
  holds the work of every other task.
- Skip the review of a conflict resolution: the resolution is new code that nobody read.
- A separate merge mechanism for delta attempts: the continued attempt and the conflicts step already do the merge;
  a second one would have to repeat their handling of failed agents, ADR numbers and setup.
- Keep the gated result in the run checkpoint: the checkpoint is rewritten by every attempt and deleted at each
  verdict, and it counts only for one text hash, which is exactly what made the gated head disappear.
