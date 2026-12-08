# 0113. The pool master closes a task that is already done, with the proof

## Status

proposed

## Date

2026-12-08

## Context

Triage often says a task is already done (tasks 873, 871 and 796 on 2026-12-08). In Autopilot mode the pool master already
checks this (task 861 and the park re-check): it reads the base branch, makes one claim per acceptance criterion
(file, line, test) and code proves every claim, including a run of the named tests on the base branch
(`PoolParkedRecheck.CheckDoneAsync`, `ParkEvidenceCollector.ProveDoneAsync`). The task is then parked with "Close the task,
or say what is missing", so a person only clicks close. The master has closed tasks before only for the weekly check
(`WeeklyCheckReview`, ADR 0055) and at a used-up budget (task 748); it never closed a task on proof of finished work.

## Decision

When Autopilot mode answers questions and the proof of a parked "already done" task says every criterion is met
(`DoneProof.AllProven`), the master closes the task itself:

- It writes a comment on the task with the proof lines (file, line, test of each criterion and the result of the test run).
- It stores one decision of kind `already-done` whose reason is the same proof. It appears in the master decisions list.
- Undo (the same one-click undo as other self-answered decisions) reopens the task and parks it for a person again with the
  proof in the reason. It is not checked a second time, so it is not closed again.
- Nothing is closed when a criterion is not proven or no criterion exists: the park stays and the question stays.
- A task labelled `person` or `security`, or one whose declared or triaged write paths match a risk path, stays with a
  person; the park says so. Only tasks the pool can close (workspace tasks) are closed; a tracker task keeps the park.

No new setting: the rule belongs to the existing master mode (`answerHumanQuestions`). The lifecycle event `closed` of
ADR 0110 is not written here; when ADR 0110 is built, this close records `closed(done)` through the same path.

## Consequences

Good: a task whose work is in the base branch leaves the queue without a person, and the evidence is on the task.

Bad: the master now closes tasks on its own proof; a wrong proof closes a task until a person undoes it. The proof is code-checked
(file, line and passing named tests on the base branch), and the close is visible and reversible.

## Alternatives considered

- Keep parking and ask a person: what happens now; it costs a click per task with the proof already in hand.
- Close on the master's word only: rejected, the proof must exist in the base branch.
- Close through `task close-merged`: that closes tasks whose own branch merged; an already-done task has no branch.
