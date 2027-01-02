# 0307. An answered security task is agent-ready and its pull request is held for a person

## Status

accepted (what happens to a task with the label `security` that no person answered is replaced by [0312](0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md);
what the hold before the merge takes as a task about security is replaced by [0345](0345-the-security-hold-judges-a-change-by-its-subject-and-not-by-its-text.md))

## Date

2026-12-29

## Context

Issue 1013: a security task was triaged three times with an unchanged base commit and a person's answer in its comments.
Each triage ended as needs-human with a new question and new options, although the answer had limited the scope. ADR 0212
and the earlier checks only stop the same question being asked again. The task could not enter the pool. Triage also mixed
two needs: what needs a person before the build (a missing decision) and what needs a person before the merge (a review).

The owner decided: once a person's answer covers the question, a security task becomes agent-ready, and its pull request
stays held for a person before the merge. An answer that does not cover the question still leads to a question.

## Decision

- A task is about security when it has the label `security`, or its title or body uses a word of security or authentication
  (`SecurityTask.Is`). The triage prompt and the hold use this one rule. The pool master reads the label through it, as before.
- The triage prompt of such a task gets one rule (`PromptLibrary.AnsweredSecurityRule`) only when the history holds a real
  answer of a person to a question of triage (`PersonAnswers.HasRealAnswer`): an answered question, or what `task answer` and
  the Inbox record. The rule asks to name the open point the answer does not cover and to ask only about it. With no such
  point the item is `agent-ready`, the answer is its scope and the review of the pull request is stated, not asked. It takes
  precedence over the general sentence about security in `triage.md` only for what the answer settled; every other reason for
  `needs-human` still applies.
- The hold reads more widely. A security task is held when a person answered or commented on it (any comment that Autopilot,
  the research step or the pool master did not write), or its text carries "## Answer from a person". When this cannot be
  read, it is held too; a pipeline that was not given the comments of its task source counts as that. A security task without
  any of these is not held.
- Every command that builds a pipeline gives a tracker project the local copies of its items, `pool run` included. Task files
  of a folder without a workspace keep no comments, so there is nothing to read.
- In the gate step (`AutopilotPipeline.Steps.cs`, not `src/Autopilot.Core/Gate/**`) a passed decision gets the warning
  `security.answered-hold` (`NeedsPersonHold.AnsweredSecurity`) and a note in `gate-log.txt`. It uses the hold of ADR 0258:
  the pull request is published as configured (a draft by default), auto-merge is refused, the pool parks the task with
  `ParkCode.NeedsPersonReview`, and no retry is used.
- A task that is not about security gets the same prompt, hold and auto-merge result as before.

## Consequences

Good: a person's answer ends the question loop, and a held change is never merged without a person's review.

Bad:

- A tracker project run from a folder without a workspace cannot read any comment, so every security task there is held.
- A comment that answers nothing (for example about priority) holds a security task too.
- Answers of the pool master are not a person's: a task that only the master answered gets neither the rule nor the hold.
- An answer written only in the tracker is not seen: Autopilot reads the comments it keeps itself, so such a task gets neither
  the rule nor the hold, unless its text carries the answer.
- The words are matched as words: "token" also means model tokens, so such a task counts as security, and "secret" is not
  matched.
- A repository whose publisher is set not to open drafts gets an ordinary pull request; only auto-merge is refused.
- The change to the triage prompt needs a person's review (ADR 0252).

## Alternatives considered

- Keep asking until nothing is open: the loop of issue 1013.
- Let the answered task auto-merge when the reviewer rates it low risk: rejected by the owner; a person reads a security change.
- Hold every security task that reaches the gate, answered or not: the words also match tasks that are agent-ready today
  without a person (model tokens), so they would need a new exception.
- Let the words also keep a question away from the pool master in Autopilot mode: the master answers such questions on
  purpose and decides itself whether one is about security, so this would change more than the owner decided.
