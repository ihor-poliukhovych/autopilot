# 0310. A conflict update is claimed and counted before it runs

## Status

accepted

## Date

2026-12-29

## Context

The main head of a conflict is stored only after the update of the published branch ended (ADR 0241, 0301), so that a
stopped pool tries the update again. Until then the conflict looks unhandled. The intake run, a process of its own that
cannot update, then queued a paid rebuild of a task whose update was still running, or before a stopped pool could try
again. An update that ended with an error the updater does not catch was repeated on every look, each time with a paid
agent run, without a limit and without a word to the person.

## Decision

- A look takes a claim on the task before it decides what to do about its pull request, and keeps it until it is done
  with the task. The claim is a task lock under a key of its own, so it ends with its process like every task lock.
  Another look leaves a claimed task alone.
- Before an update starts, the base head, a count and the time are stored in `conflict-updates/<number>.json` in the
  project folder of the workspace. The file is removed when the base head is stored as handled.
- A stop or cancellation, and a missing claim of the task source, take the count back. An error counts and is written to
  the task comment. A killed process cannot say how it ended, so its update stays counted.
- After two counted tries on one base head the task is commented and rebuilt. A new base head starts the count again.
- A look that cannot update leaves a task with an unfinished update on the same base head alone for two hours, then queues
  the rebuild; an update that waits for a missing claim counts as unfinished too. When both tries are used up, or the base
  head has moved since, it queues the rebuild at once.

## Consequences

Good: one task is never updated and rebuilt at once, a failing update costs at most two agent runs per base head, and a
task is not stuck when no pool runs.

Bad: after a stopped or killed pool, with no other pool run, the rebuild comes up to two hours later. Two kills of the
process during an update on the same base head lead to a rebuild although the update itself may be fine. An older build
reads neither the claim nor the file and behaves as before.

## Alternatives considered

- New columns in `pool_conflict_requeues`: rejected, a migration makes the workspace unreadable for an older build.
- Store the process id and start time next to the count: rejected, the task lock already tells a live owner from a dead
  one and from a reused process id.
- Count only, without a claim: rejected, the intake run could not tell a running update from an abandoned one.

## Relation to other records

Amends ADR 0227, 0241 and 0261 for the conflict look: what is rebuilt and when. ADR 0301 is not changed.
