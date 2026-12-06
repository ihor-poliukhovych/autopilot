# 0062. In Autopilot mode the master decides the process-improvement Inbox question

## Status

accepted

## Date

2026-12-06

## Context

ADR 0057 made the Inbox ask "Should this process improvement go into the pool?" for every open `process-improvement`
task outside the pool. In Autopilot mode (`AnswerHumanQuestions`) the pool master already answers triage questions, but
this question has no triage verdict and never reached it, so the owner got it anyway. The rule also asked about a task
a person builds (label `person`, or text that says "Do not add this task to the pool"), which is wrong.

## Decision

- The Inbox rule skips a task with the label `person` or a text that says, in any case, "do not add this task to the
  pool" (`ProcessImprovementReview.IsPersonLed`).
- `ProcessImprovementReview` runs after each parked re-check of the pool (the same trigger, the same budget and the same
  `PoolDecisionLimit`). Only in Autopilot mode. For each open process-improvement task that is not in the pool, not
  parked and has no earlier decision, it asks the master with two options (add, leave out). Code checks the answer with
  `MasterGuard.ParkReason`; a `stayHuman` category (secrets, paid), a secret or a sensitive path in the text
  (`MasterGuard.SafetyNet`), a master that did not decide or called the answer irreversible, all leave the question for
  the person. One run per task: a task is never decided twice, also after an undo.
- The answer is a `process-improvement` decision with the master's reason. "Add" also puts the task in the pool. The
  Inbox rule hides a task with such a decision that is not undone. Undo (`SelfAnsweredAudit.Undo`) takes an added task
  out of the pool again, marks the decision undone and the question is the person's again.
- Not changed: merge approvals for `paths.risk` and `paths.protected` ("Merge waits for you"), `stayHuman` categories,
  and anything the master leaves to a person. The re-check of parked tasks already puts back a task whose dependency
  merged or whose cause is gone; it is not changed here.

- The same pass runs `WeeklyCheckReview` for the `Weekly check:` comments of the `stale-triage` schedule, which cannot
  close tasks (ADR 0055). Groups `split`, `done` and `duplicate` only. Code finds the evidence (children exist, the named
  commit is in main, the other task is open); if it is missing the task is kept with a comment, otherwise one master run
  confirms and the task is closed. Never a task with the label `person`, one in the pool or running, or one whose
  `autopilot/<id>` branch is not merged (a pull request may be open). One `weekly-check` decision per task, undone by
  reopening it. `blocked`, `stale-draft` and `keep` get no action.

## Consequences

Good: the owner no longer sees process-improvement questions in Autopilot mode, and each one has a reason and an undo.

Bad: the master can queue a task the owner would have left out; the undo is one click and a task is decided once.
Follow-ups, not done here: the master closing a parked task whose parent was split or whose "already done" proof passed
(today a person closes it), and other Inbox kinds with a mechanical reason.

## Alternatives considered

- Decide in the Inbox request: no, an agent run must not hang a page load, and the pool owns the budget and the window.
- Reuse the triage-question path (`AnswerAsync`): it works on a queued task with a triage verdict; these tasks have
  neither, and that code is being changed by another task.
- Hide the question in Autopilot mode without a decision: the owner would lose the question and nothing would be recorded.
