---
title: The pool master reviews Inbox questions outside the pool
kind: feature
tags: [pool, pool-master, inbox, undo]
status: current
updated: 2026-12-08
sources: [843, 826, 825]
roles: [triage]
---
# The pool master reviews Inbox questions outside the pool

The pool master answers the needs-human questions of tasks that are in the pool. A question of a backlog task waited
for a person for ever, even when the master would pick its recommended option. "Let the master review" runs the master on
those questions, on a person's click only. There is no background sweep.

## Rules

- The same code as the pool: `MasterAnswering` (moved out of `PoolRunner.AnswerAsync`) decides both. The always-ask
  categories (Autopilot mode narrows them to `stayHuman`), `MasterGuard.SafetyNet` (security, secrets, risk paths, paid),
  `MasterGuard.ParkReason`, the carry-over of an earlier decision, the master retries and the decision limit
  (`PoolDecisionLimit`) are not copied.
- The mode does not need to be on: the click is the consent. With the mode off every always-ask category stays with a person.
- Which questions: a local task, in the Inbox with a fresh needs-human verdict, not in the pool, not parked, not dismissed,
  not asked again after a person answered, not waiting for an open task, not being triaged or run now
  (`MasterReviewEligibility`). A tracker item stays with a person.
- One review per project at a time, started from the web or the command line (`MasterReviewStore`, table
  `pool_master_reviews`). The tables and the `pool_decisions.outside_pool` column are made by numbered migrations (039 to 041, ADR 0201), not in code.
- Oldest question first. Before each master run the review checks the decision limit and the agent-run budget
  (`maxAgentRuns` over 24 hours, `stopAtUsagePercent`); the re-triage after an answer counts as an agent run too. At the
  decision limit the question and all after it stay with a `held` note. A master that cannot run ends the review with that reason.
- A review never adds a task to the pool, removes one, parks one or pauses the pool.

## What it leaves

- An answered question: the master's line is written into the task, one decision (`answer`) with `OutsidePool = true` is
  stored and the task is triaged again. The triage verdict as it was is saved with the decision.
- A question the master must not answer stays in the Inbox with a note (`left-to-you`, `held` or `not-run`, the reason, the
  time). `GET /inbox` gives it as `masterReview` on the item. The note is dropped when the triage verdict is newer, or
  when the question is answered.

## Undo

`POST /api/projects/{key}/pool/decisions/{id}/revert` and `autopilot pool decisions revert` on an outside-pool decision
remove the master's answer from the task and restore the saved verdict, so the question shows in the Inbox again. No
agent runs, the task is not added to the pool and not parked. The decision leaves `GET /inbox/answered`. Undo of
in-pool decisions is unchanged.

## Where

- Web: `POST /api/projects/{key}/inbox/master-review` with an optional `{ "id": "<n>" }` starts `autopilot pool
  master-review` in the background and returns `{ total }`; 409 while a review runs, 400 when the master is off or the id is
  not eligible. `GET /api/projects/{key}/inbox/master-review` gives `{ running, done, total, currentId, summary, masterOn }`.
  `GET /inbox` gives each question `masterReviewEligible` and `masterReview`.
- CLI: `autopilot pool master-review [--id <n>] [--json]` runs the review and waits. One line per question
  (`#n answered: ...`, `#n left to you: ...`, `#n not reviewed: ...`), then the summary. Exit 0 when the review ran,
  also when some questions stay.
- Inbox page (`inbox.js`): "Let the master review (N)" on the bar (asks once, states the cost of up to 2N agent runs) and
  "Let the master review" in the open question. The answers show in "Answered by the master" with Undo.

## The GitHub intake runs it too (ADR 0276, #901)

- After its triage step, a `github-intake` run with Autopilot mode and the pool master on runs this same review
  (`arrivals`, so a question is looked at once per triage) on the open needs-human `from-github` tasks that are not in the
  pool. Every rule above holds. With the mode or the master off the intake does not run it
  (`IntakePoolReview.ReviewsNeedsHuman`). A review that cannot start leaves the tasks waiting.
- Afterwards the intake's pool decision (`IntakePoolReview`, or `autoQueue agent-ready`) covers every open agent-ready
  `from-github` task not in the pool, so a task answered by the master, or earlier from the Inbox, is offered once. A task
  that has an intake decision, or that a person took out, is not put back. A run may then start through `IntakePoolAutoStart`.
- The report counts the open `from-github` tasks that wait for a person; with nothing new its first line says
  "Nothing new, but N open tasks wait for a person (...)".
- `autopilot pool add` calls `PoolAutoStart.TryStart` and prints that a run started or why none did.

## The master does not answer again a question its own answer did not settle (ADR 0332, task 1340)

On arrival (`MasterArrival.New`), the master's answer starts a new triage, which used to make the question new after every
answer (task 1216 was answered four times in five minutes). Now, when the master answered a question (an outside-pool
`answer` decision) and triage, run after it, still says needs-human, the question is left to the person:

- It is new again only when something other than the master changed after the last answer
  (`MasterReviewScope.ChangedAfter`): the task text (not the master's own answer lines, `Text changed by pool master`), a
  comment by a person (not `pool master` or `autopilot`), a label change.
- At most `MasterArrival.MaxAnswersPerQuestion` (3) master answers per question, whatever changes between them.
- When it stops, `MasterArrival.New` stores a `left-to-you` note that says the master stopped and what the person must do
  (answer in a comment or change the task, or take it); the Inbox shows it as `masterReview`.
- A question the master never answered is reviewed as before. A task or a merge the answer waits for is not watched on its own:
  the `depends-on` label of the task (a changed label) and the open-task rule of `MasterReviewEligibility` cover it.

## Tests

`PoolMasterReviewTests` (Core: answered and left, decision limit, used-up budget, Undo, one review at a time, the stop after an answer triage did not settle),
`InboxMasterReviewTests` and `InboxMasterReviewPageTests` (Web), `PoolUnattendedCliTests` (CLI, with a fake agent).

See also [Autopilot mode](autopilot-mode.md).
