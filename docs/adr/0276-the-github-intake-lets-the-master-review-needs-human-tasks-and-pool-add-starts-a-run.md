# 0276. The GitHub intake lets the master review needs-human tasks, and `pool add` starts a run

## Status

accepted

## Date

2026-12-26

## Context

In Autopilot mode with the pool master on, `github-intake` triaged new issues every hour but stopped at needs-human. The
master answered such a question only from the Inbox page or `pool master-review`, so with no UI and no pool run alive
a question waited for hours (17, 8 and 2 hours were seen, issue #901). A task the master answered became agent-ready but
was not offered to the pool decision again. A task that another automation queued with `autopilot pool add` waited
3 hours, because ADR 0204 starts a run for the intake and the web UI only. ADR 0204 and ADR 0207 stay as they are.

## Decision

- After its triage step the `github-intake` run, only with Autopilot mode and the pool master on
  (`IntakePoolReview.ReviewsNeedsHuman`), runs the master review (`PoolMasterReview`, `MasterAnswering`) on the open
  needs-human `from-github` tasks that are not in the pool and only for questions the master has not looked at yet. All
  rules stay: stayHuman, security and authentication, risk paths, the decision limit and the agent-run budget. A
  review that cannot start leaves the tasks waiting and does not fail the intake.
- The pool decision (`IntakePoolReview`, or `autoQueue agent-ready`) then runs on every open agent-ready `from-github`
  task that is not in the pool, including one the master just answered or a person answered earlier. A task with an
  intake decision, or one a person took out of the pool, is not put back.
- `autopilot pool add` is a queue-in event like the intake and the UI: it calls `PoolAutoStart.TryStart` under the
  conditions of ADR 0204 and prints either that a run started or why none did.
- The intake report counts the open `from-github` tasks that wait for a person. A run with nothing new but waiting
  tasks says so on its first line.

## Consequences

Good: a question and the task behind it no longer wait for someone to open the UI; a task queued from the command line
does not wait for the next scheduled run; the report does not hide waiting tasks.

Bad: the intake run can start agent runs for the master and the retriage, which count against the agent-run budget. The
intake process builds a second pipeline for the review.

## Alternatives considered

- A background sweep in the pool loop: ADR 0101 keeps the intake out of the pool loop.
- Review only the tasks created in this run: tasks imported while the master was off would keep waiting.
