# 0013. Event log per task

## Status

accepted

## Date

2026-12-02

## Context

Task 636. The owner decided (2 Dec) that the pool, the task queue and the pipeline steps run on events, so it is
easy to see what happened to a task, to roll back a step and to restore after a crash or a restart.

Today the state of one task is spread over many places, and each place keeps only the latest value:

- **Workspace database tables** that are overwritten: `pool_items` (queue and position), `pool_parked`,
  `pool_status` (slot state and stage), `pool_task_failures`, `pool_agent_failures`, `pool_park_reviews`,
  `pool_put_back_undo`, `jobs`, and `tasks.state`.
- **Tables that already append**, each with its own shape: `task_history`, `task_comments`, `pool_decisions`,
  `pool_integration_merges`, `runs`, `agent_runs`, `pool_run_events` (per pool run), `pool_run_history`,
  `shadow_records`.
- **Files**: triage verdicts in `.autopilot/out/triage/<id>.json`, `checkpoint.json` in a run folder (how far an
  unfinished run got), the gate report, the research report.

The step strip on the Tasks and Pipeline pages is rebuilt on every read from several of these at once
(`PipelineSteps.CardOf` reads the tracker state, labels, triage file, last run, active job and pool membership;
`PipelineLiveSteps.StagesOf` reads `agent_runs` and the slot stage). The Inbox (`TaskOperations.InboxAsync`) joins the
task list, the triage files, `pool_parked`, the master decisions and the research folder. Because the sources are
updated at different times and some are overwritten, the result can disagree with itself: task 623 found 51 tasks
merged into main but still open and drawn with a red Merge step.

What we must keep:

- Everything is local, in the one workspace SQLite database (ADR 0004). No server process, no extra service.
- Old data keeps reading. Old step and stage names (Start, Qualify, Implement, Verify dev, Verify prod) are read as
  the new ones (task 635): Intake, Triage, Spec, Build, Review, Approve, Merge, Verify, Done.
- Side effects outside the database (git commits and merges, pull requests, files) cannot be part of a database
  transaction.
- The pool keeps running while this is built: the change goes in one projection at a time.

## Decision

1. **One append-only table `task_events` in the workspace database** holds every change of a task as an event with
   time, actor, step and data. A row is never updated or deleted. A correction is a new event.
2. **It is a local log, not a message broker.** Writers call one store class in the same process, inside the
   transaction that already writes their own data. Nothing subscribes, nothing is delivered, there is no queue to
   run. Readers fold the events of a task (or read a cached projection of them).
3. **The pool queue, the step strip, the Inbox and the counters become projections** of the events. A projection is
   a pure function of the events; its cached table can be dropped and rebuilt from the log at any time.
4. **Rollback of a step is a new event** (`StepRolledBack`) that makes the events of that step and the later steps no
   longer count for the projections. Nothing is deleted. The git side of a rollback is done by the pool and recorded
   as events too.
5. **Restore after a restart reads the log**: a step that started and has no finish, whose owner is no longer alive,
   gets a `RunInterrupted` event, and the next run goes on from the last finished step. This replaces
   `checkpoint.json` in the end.
6. **Every event has an idempotency key** where the fact has a natural identity (a commit sha, an agent run id, a
   decision id). Writing the same fact twice keeps one row.
7. **Old data is imported once** into events with actor `import`. The old tables are not changed or dropped by this
   ADR; they are dropped only by a later ADR once no code reads them.
8. **Pool-level state stays where it is**: locks and heartbeats (they are leases, not history), pause, overrides,
   the per-run log `pool_run_events` and `pool_run_history`. Cost and token rows stay in `agent_runs`; events point to
   them by id.

The event list, the table shape, the projections, rollback, restore, import and the first slice are in
[docs/design/event-log.md](../design/event-log.md).

## Consequences

Good:

- One place answers "what happened to this task, when and who did it". The task history tab, the step strip log and
  a support question read the same rows.
- The step strip, the queue and the Inbox cannot disagree with each other, because they fold the same events.
- A step can be rolled back without losing what it did: the rolled-back events stay visible.
- After a crash the pool knows exactly which step was running and what it had finished, from data written as it
  went, not from a file written at the end.
- A projection bug is fixed by fixing the fold and rebuilding; the data was never lost.
- Tests get simpler: a projection test is a list of events in and a state out, no database.

Bad:

- During the move there are two writers for the same fact (the old table and the event). Until a projection is
  switched over, the two can drift; the first slices compare them in tests and in a shadow check.
- Every writer of task state must be found and changed. A missed writer makes a projection wrong; the old reader
  fallback hides it until it is retired.
- The log grows without bound. At about 50 events per task and 650 tasks it is about 30 000 rows today, which SQLite
  reads in milliseconds; a cached projection table keeps list pages fast.
- Side effects in git and on GitHub stay outside the transaction. A process killed between the side effect and the
  event leaves a gap; restore must reconcile (compare the branch head with the last recorded commit).
- Event data shapes become a contract. Changing one needs a version number and a reader for the old shape.

### Open questions for the owner (answered)

The owner accepted all seven proposals as written (task 795, 8 Dec 2026).

1. **Who may roll back a step?** Proposal: the owner from the UI or CLI only; the master in Autopilot mode only
   inside the retry rules it already has.
   **Decided:** the owner from the UI or CLI only; the master in Autopilot mode only inside the retry rules it already has.
2. **Can a rollback cross Merge?** Proposal: rolling back Merge or later makes a revert commit on the pool branch
   (as a failed post-merge check does today); a merge into `main` by a person is never rolled back by Autopilot.
   **Decided:** rolling back Merge or later makes a revert commit on the pool branch (as a failed post-merge check does today); a merge into `main` by a person is never rolled back by Autopilot.
3. **Is the full text kept in events?** Proposal: no. Events keep hashes, short summaries and pointers (task text in
   `tasks`, reports in files, cost in `agent_runs`). Answers to questions and master decisions are kept in full,
   because they are decisions.
   **Decided:** no. Events keep hashes, short summaries and pointers (task text in `tasks`, reports in files, cost in `agent_runs`). Answers to questions and master decisions are kept in full, because they are decisions.
4. **Does `task_history` become a projection?** Proposal: yes. The History tab renders events; the old table is kept
   read-only for the imported rows.
   **Decided:** yes. The History tab renders events; the old table is kept read-only for the imported rows.
5. **Tasks that live in a tracker (GitHub issues)**: are events synced back as comments? Proposal: no, the log stays
   local; the existing comment sync is unchanged.
   **Decided:** no, the log stays local; the existing comment sync is unchanged.
   Note: ADR 0110 (proposed) later adds write-back of task lifecycle events to the task source; it reads its own outbox (ADR 0033), not `task_events`, so this decision stands.
6. **How long are events kept?** Proposal: forever, with an export of one task's events as JSON lines for support.
   **Decided:** forever, with an export of one task's events as JSON lines for support.
   Note: ADR 0110 proposes retention for its outbox records; that outbox is separate from `task_events`.
7. **When are the old tables dropped?** Proposal: one release after the last reader moved, by a new ADR.
   **Decided:** one release after the last reader moved, by a new ADR.

## Alternatives considered

- **A message broker or an event store server** (RabbitMQ, Kafka, EventStoreDB). Rejected: Autopilot is one local
  tool on one machine (ADR 0001, 0004). A broker adds a process to install, start and keep alive, and delivery
  semantics we do not need: our writers and readers live in the same process and the same database.
- **Keep the current tables and add more history tables.** This is what grew `task_history`, `pool_run_events`,
  `pool_decisions` and `shadow_records`: four logs with four shapes, still next to overwritten state. It does not give
  one answer, and rollback would need code in every table.
- **Full event sourcing of everything, including projects, settings and the pool run.** Rejected for now: the pain
  is in task state. Settings already have `settings_changes`; the pool run has `pool_run_events`.
- **Files per task (JSON lines in the run folder).** Easy to read, but no transaction with the rest of the state, no
  unique keys for idempotency, and slow to fold across 650 tasks for a list page. An export to JSON lines is kept as a
  read-only view instead.
- **Deleting events on rollback.** Simpler projections, but it loses exactly the history the owner asked for.
