# 0226. A person's answer lifts the master's security deferral

## Status

accepted

## Date

2026-12-18

## Context

Issue 751, task 1135. A person answered three security questions with `task answer --option 1`. Triage then marked the
tasks agent-ready, but on pool entry the pool master left each one to a person again (rule `security`), and the tasks
came back to the Inbox as if unanswered.

## Decision

- A person's answer that was not undone, on an unchanged task text, lifts the master's security deferral. A person's
  answer is a comment written by `TriageAnswer.Record` (the Inbox, `task answer`). The text is unchanged when no later
  edit is in the task's history, except the master's own appended answer lines ("pool master" as author). A master
  rewrite of the task (budget end, author `EarlierAnswers.MasterRewriteAuthor`) is a new text and counts as an edit.
- The lift covers the two code checks of Autopilot mode (the `security` label, a question about loosening a check) and a
  master answer that names rule `security`. The master then writes no answer; the task's history gets the line
  "decided by a person on <date>" (the date of the answer) and the task goes on.
- An answer written only by the master ("Answer: ... (pool master)", "Decided (pool master)", "Assumed (pool master)")
  is not a comment of a person and does not lift the rule; neither does a decision that Undo reopened.
- Edited text after the person's answer brings the security hold back.
- Secrets, stored-data, contracts, paid, settings and rules (the `stayHuman` categories, `SafetyNet`) are unchanged.

## Consequences

A person's decision is never asked again for the same text. `PoolTaskInfo.PersonDecidedAt` carries the date, set by
`PipelinePoolTasks.DescribeAsync` from `EarlierAnswers.PersonDecidedAt`.

Good: the person's decision is respected and the task runs. Bad: a person who answered loosely cannot be second-guessed
by the master for the same text; they must edit the task or undo to bring the hold back.

## Alternatives considered

- Lift every `stayHuman` category: rejected, secrets, paid and the others carry risks a single answer does not cover.
- Let a master answer lift the rule too: rejected, the rule exists so a person decides.
- Remember the answer without comparing the text: rejected, an edited task may be a different change.
