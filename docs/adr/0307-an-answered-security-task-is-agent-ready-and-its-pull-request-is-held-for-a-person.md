# 0307. An answered security task is agent-ready and its pull request is held for a person

## Status

accepted

## Date

2026-12-29

## Context

Issue 1013: a security task was triaged three times with an unchanged base commit and a person's answer in its comments.
Each triage ended as needs-human with a new question and new options, although the answer had limited the scope. ADR 0212
and the earlier checks only stop the same question being asked again. The task could not enter the pool. Triage also mixed
two needs: what needs a person before the build (a missing decision) and what needs a person before the merge (a review).

Decided by Ihor on 2026-12-28: option (a).

## Decision

- When a task is about security or authentication (`MasterGuard.IsSecurityOrAuth`) and a person has answered (an answered
  question or a local answer), the triage prompt gets one rule (`PromptLibrary.AnsweredSecurityRule`): name the open point the
  answer does not cover and ask only about it. With no such point the item is `agent-ready`, the answer is its scope and the
  high risk is stated as "a person reviews the pull request", not asked as a question. An answer that does not cover the
  question still leads to a question.
- The same rule tells the two needs apart: a missing decision is needed before the build (`needs-human`, about the open point
  only); the review of the pull request is needed before the merge and never makes the item `needs-human`.
  A task without an answer, or not about security, gets the prompt as before.
- Such a task stays held before the merge. In the gate step (`AutopilotPipeline.Steps.cs`, not `src/Autopilot.Core/Gate/**`)
  a passed decision gets the warning `security.answered-hold` (`NeedsPersonHold.AnsweredSecurity`) and a note in
  `gate-log.txt`. It uses the hold of ADR 0258: the pull request is published as a draft, the pool parks the task with
  `ParkCode.NeedsPersonReview`, and no retry is used.
- `AutoMergeRules.WhyNot` and `WhyNotRated` refuse auto-merge when that warning is present. Other tasks get the same result as
  before.
- No eval case is added by this change; the master session adds them by hand (the eval path is not writable by the agent).

## Consequences

- A person's answer ends the question loop, and the risk is carried by the review of the pull request, never by auto-merge.
- The hold is from the existence of an answer: the pool master's own answers are not told apart in the pipeline, which only
  makes the hold more often, never less.
- The change to the triage prompt needs a person's review (ADR 0252).

## Alternatives considered

- Keep asking until nothing is open: the loop of issue 1013.
- Let the answered task auto-merge when the reviewer rates it low risk: rejected by the owner; a security change is read by a person.
