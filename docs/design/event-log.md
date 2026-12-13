# Event log per task

Task 636, slice 1 (design only). The decision and the open questions are in
[ADR 0013](../adr/0013-event-log-per-task.md). This page is the detail: the events, the table, the projections, rollback,
restore, import, idempotency and the first slice to build.

Step names follow task 635: **Triage, Spec, Build, Review, Approve, Merge, Verify, Done** (Intake and Triage are one step since ADR 0167). Every step shows one
of five states: waiting, running, passed, failed, needs a person.

## 1. The table

One table in the workspace database, added by the next migration (`021-task-events.sql`).

```sql
-- Every change of a task, in the order it happened. Append only: no code updates or deletes a row.
CREATE TABLE IF NOT EXISTS task_events (
    id          INTEGER PRIMARY KEY AUTOINCREMENT, -- global order; projections remember the last id they applied
    project_key TEXT    NOT NULL,
    task_id     TEXT    NOT NULL,                  -- the work item id (local task number or tracker id)
    seq         INTEGER NOT NULL,                  -- 1, 2, 3 ... per task; guards against two writers at once
    at          TEXT    NOT NULL,                  -- UTC stamp (Db.Stamp)
    kind        TEXT    NOT NULL,                  -- event name, see section 2
    step        TEXT    NULL,                      -- Intake ... Done, or NULL for an event of no step
    actor       TEXT    NOT NULL,                  -- see "Actors" below
    run_id      TEXT    NULL,                      -- the pool run, when a pool run wrote it
    attempt     INTEGER NULL,                      -- the attempt of the task in that run
    data        TEXT    NOT NULL DEFAULT '{}',     -- JSON, shape set by kind and version
    version     INTEGER NOT NULL DEFAULT 1,        -- version of the data shape of this kind
    dedupe_key  TEXT    NULL,                      -- natural identity of the fact, see section 7
    reverts     INTEGER NULL                       -- for StepRolledBack, DecisionReverted, Unparked ...: the event it undoes
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_task_events_seq   ON task_events (project_key, task_id, seq);
CREATE UNIQUE INDEX IF NOT EXISTS ux_task_events_dedupe ON task_events (project_key, dedupe_key) WHERE dedupe_key IS NOT NULL;
CREATE INDEX        IF NOT EXISTS ix_task_events_kind  ON task_events (project_key, kind, id);
```

**Actors.** `owner` (a person in the UI or CLI), `master` (the pool master), `pool` (the pool runner itself),
`agent:<role>` (triage, spec, implementer, reviewer, gate, verify), `tracker` (a sync from GitHub or another tracker),
`restore` (written while the pool recovers after a restart), `import` (the one-time import of old data).

**Rules for writers.**

- Append through one class, `TaskEventStore.Append(taskId, kind, step, actor, data, dedupeKey, expectedSeq?)`, in the
  same SQLite transaction as any other write the caller makes.
- `seq` is `MAX(seq) + 1` for the task, computed in the transaction. A writer that read the task's state first passes
  the `seq` it saw; if another writer appended in between, the unique index fails and the writer reads again.
- Unknown kinds are read back as a raw event (kind as text, data as JSON), never as an error, so a newer writer does
  not break an older reader.
- Old step names in stored data are read through the task 635 aliases (Start and Qualify → Triage,
  Implement → Build, Verify dev / Verify prod → Verify).

## 2. The events

Data lists the JSON fields. "Writes it" names the code that writes the same fact today, so the event is added next to
it. Events keep hashes, summaries and pointers; long text stays where it is (open question 3 of the ADR).

### Intake

| Event | Data | Writes it |
|---|---|---|
| `TaskCreated` | title, textHash, author, source (local, tracker, split, import), parent | `LocalTaskService` create, `TrackerImportService`, `TaskSplit` |
| `TaskEdited` | fields changed, textHash | `LocalTaskService` update, `TaskSyncService` |
| `LabelsChanged` | added, removed | `LocalTaskService`, triage label writer |
| `CommentAdded` | commentId, author, summary | `LocalTaskService` comment (text stays in `task_comments`) |
| `AddedToPool` | position, by | `PoolService` / `PoolTasks` add |
| `PoolPositionSet` | position | pool reorder |
| `RemovedFromPool` | reason (by person, closed, merged, split) | `PoolService` remove, pool prune |

### Triage

| Event | Data | Writes it |
|---|---|---|
| `StepStarted` | sub-step, agentRunId | pipeline triage step (generic, see "Any step") |
| `TriageVerdict` | label (agent-ready, needs-human, split, decline ...), textHash, baseCommit, summary | `TriageStore.SaveAsync` |
| `QuestionAsked` | question, to (owner or master), category | triage, `PoolWaiting` question codes |
| `QuestionAnswered` | answer, by (owner, master), decisionId, selfAnsweredForHuman | Inbox answer, `PoolMaster` |
| `DecisionReverted` | decisionId, reason; `reverts` = the answer event | undo of a master decision (`pool_decisions.reverted_at`) |

### Spec

| Event | Data | Writes it |
|---|---|---|
| `SpecWritten` | path, hash, mockup path | the spec step (tasks 627, 630) |
| `SpecApproved` | by | owner, when the project asks for it |

### Build

| Event | Data | Writes it |
|---|---|---|
| `SessionStarted` | agentSessionId, sub-step | implementer start (replaces `RunCheckpoint.Session`) |
| `SliceCommitted` | slice, sha, branch, baseSha | implementer commit (replaces the checkpoint slice list) |

### Review

| Event | Data | Writes it |
|---|---|---|
| `ReviewResult` | round, verdict (passed, findings), findingsCount, findings (short) | reviewer rounds, self-review, slice review |

### Approve

| Event | Data | Writes it |
|---|---|---|
| `GateVerdict` | verdict (passed, rejected), highRisk, reportPath | gate (`runs.gate_verdict`, history kind `gate`) |
| `DraftPublished` | branch, prUrl | `LocalPublisher` (history kind `draft`) |

### Merge

| Event | Data | Writes it |
|---|---|---|
| `MergedIntoPoolBranch` | branch, sha, taskBranch | `IntegrationService` (`pool_integration_merges`, run event `TaskMerged`) |
| `MergeUndone` | branch, revertSha, reason | failed post-merge check |
| `PersonDecided` | decision (merged, rejected), prUrl | `runs.human_decision`, run events `PersonApproved` / `PersonRejected` |

### Verify

| Event | Data | Writes it |
|---|---|---|
| `VerifyResult` | env (dev, prod), result (passed, failed), detail | post-merge check, `verified:*` labels |

### Done

| Event | Data | Writes it |
|---|---|---|
| `TaskClosed` | reason (merged, verified, rejected, by person, split) | `LocalTaskService` close, pool close after merge (task 623) |
| `TaskReopened` | by, reason | `LocalTaskService` reopen |
| `ReportReady` | path | research tasks (a report for a person to read) |

### Any step

| Event | Data | Writes it |
|---|---|---|
| `StepStarted` | sub-step, agentRunId | every place that starts an agent run or a pool stage (`AgentRunStore` start, `pool_status.stage`) |
| `StepFinished` | sub-step, result (passed, failed, needs-person, skipped), agentRunId, error | `AgentRunStore` end |
| `StepRolledBack` | toStep, anchorEventId, reason, gitAction; `reverts` = anchor | owner (UI, CLI) |
| `RunInterrupted` | step, runId, lastEventId | restore (section 5) |
| `Parked` | category, reason, failures | pool park (`pool_parked`, run event `TaskParked`) |
| `Unparked` | by, reason; `reverts` = the Parked event | person, re-check (`PoolParkedRecheck`), put back |
| `RetryCounted` | failures | pool (`pool_task_failures`) |
| `AgentFailed` | reason | pool (`pool_agent_failures`) |
| `ParkReviewed` | extraUsed, held, blocked, doneProven | `PoolParkedRecheck` (`pool_park_reviews`) |
| `NoteLeft` | note | `PoolMaster` (`pool_task_notes`) |
| `MasterDecision` | kind (answer, failure), question, answer, reason, category, decisionId | `PoolMaster` (`pool_decisions`) |

Pool-level facts are not task events: pause, resume, budget stop, heartbeats, locks, overrides and the run summary
stay in `pool_pause`, `pool_heartbeats`, `task_locks`, `project_locks`, `pool_overrides`, `pool_run_events` and
`pool_run_history`.

## 3. The projections

A projection is a pure function `Fold(IEnumerable<TaskEvent>) → State`. It does no I/O and is tested with event lists.
For one task it is folded on read (a task has tens of events). For lists, a cached table holds one row per task and is
updated in the same transaction as the append; it remembers `last_event_id` and can be rebuilt from the log with
`autopilot events rebuild`.

```sql
-- Cache of the projections, one row per task. Disposable: rebuilt from task_events at any time.
CREATE TABLE IF NOT EXISTS task_state (
    project_key    TEXT NOT NULL,
    task_id        TEXT NOT NULL,
    last_event_id  INTEGER NOT NULL,
    step           TEXT NOT NULL,      -- the furthest step that counts
    step_state     TEXT NOT NULL,      -- waiting, running, passed, failed, needs-person
    strip_json     TEXT NOT NULL,      -- the nine steps with state and chips
    in_pool        INTEGER NOT NULL,
    position       INTEGER NULL,
    parked         INTEGER NOT NULL,
    waits_for      TEXT NULL,          -- PoolWaitGroup: you, other-task, slot, pool
    inbox_kind     TEXT NULL,          -- question, parked, draft, report
    failures       INTEGER NOT NULL,
    closed         INTEGER NOT NULL,
    PRIMARY KEY (project_key, task_id)
);
```

| Projection | Folds | Replaces today |
|---|---|---|
| **Step strip** (per task: nine steps, each with a state and chips, plus the log groups of the detail panel) | `StepStarted`, `StepFinished`, `TriageVerdict`, `SpecWritten`, `SliceCommitted`, `ReviewResult`, `GateVerdict`, `DraftPublished`, `MergedIntoPoolBranch`, `MergeUndone`, `PersonDecided`, `VerifyResult`, `TaskClosed`, `Parked`, `QuestionAsked`, `RunInterrupted`, `StepRolledBack` | `PipelineSteps.CardOf` inputs (tracker state, labels, triage file, last `runs` row, active `jobs` row, pool membership), `PipelineLiveSteps.StagesOf` (`agent_runs` order and roles, `pool_status.stage`), the log of `PipelineRunView` |
| **Pool queue** (tasks in the pool, order, running or waiting, and whom they wait for) | `AddedToPool`, `PoolPositionSet`, `RemovedFromPool`, `Parked`, `Unparked`, `RetryCounted`, `AgentFailed`, `ParkReviewed`, `StepStarted` / `StepFinished`, `RunInterrupted`, `TaskClosed`, `MergedIntoPoolBranch` | `pool_items`, `pool_parked`, `pool_task_failures`, `pool_agent_failures`, `pool_park_reviews`, `pool_put_back_undo`, the state and stage of `pool_status` (the live lease stays in `task_locks` and heartbeats) |
| **Inbox** (what waits for a person) | `QuestionAsked` without a later `QuestionAnswered`; `Parked` whose wait group is You without `Unparked`; `DraftPublished` without `PersonDecided`; `ReportReady` without `TaskClosed`; answered items for the "answered" tab | `TaskOperations.InboxAsync` joining the task list, triage files, `pool_parked`, `pool_decisions` and the research folder |
| **Counters** (switcher badges, pool page numbers, self-check) | the `task_state` rows (`inbox_kind`, `in_pool`, `step_state`) and kind counts in a time window (`MergedIntoPoolBranch`, `Parked` since the last `PersonDecided`) | the counters endpoint calling `InboxAsync`, `PoolRunEventStore.MergesAndParks` / `MergedTaskIds`, the counts written into `pool_run_history` |
| **Task history** (History tab) | every event, rendered as one line | `task_history` reads (the table stays read-only for imported rows) |
| **Resume point** (where the next run of a task goes on) | last `StepFinished` passed, `SliceCommitted`, `SessionStarted`, `ReviewResult` findings not yet fixed, minus anything rolled back | `checkpoint.json` (`RunCheckpoint`) |

How a step's state is folded:

- **running**: a `StepStarted` of the step with no `StepFinished` and no `RunInterrupted` after it.
- **passed**: the step's closing event says so (`TriageVerdict` agent-ready, `GateVerdict` passed,
  `MergedIntoPoolBranch`, `VerifyResult` passed for every configured env, `TaskClosed` for Done) or a `StepFinished`
  passed.
- **failed**: `StepFinished` failed, `GateVerdict` rejected, `MergeUndone`, `VerifyResult` failed, `RunInterrupted`
  with retries used.
- **needs a person**: an open `QuestionAsked`, a `Parked` in the You group, a `DraftPublished` waiting for
  `PersonDecided`.
- **waiting**: anything else before the furthest step reached.

A merged task is never red: `MergedIntoPoolBranch` makes Merge passed, and a draft waiting for a person is
needs-a-person, not failed (task 623).

## 4. Rollback of a step

A person rolls a task back to the start of a step, for example "Build again from the triage verdict".

1. Allowed only when the task is not running (no live `task_locks` lease). The pool is not paused for it.
2. The command finds the **anchor**: the first event of the target step after the last rollback. It appends
   `StepRolledBack { toStep, anchorEventId, reason, gitAction }`.
3. **Projections ignore** every event with `id >= anchorEventId` and `id < rollback.id` whose step is the target step
   or a later one. Earlier steps and events of no step (comments, labels) still count. The ignored events stay in the
   log and the History tab shows them struck through under the rollback line.
4. **Git**, done by the pool's code, not by the log:
   - back to Build or earlier: the task branch is reset to the `baseSha` of the first ignored `SliceCommitted`
     (a new branch name if the old one was pushed, so nothing is force pushed); recorded in `gitAction`.
   - back across Approve: the draft PR is closed with a comment; recorded as data.
   - back across Merge: a revert commit on the pool branch, recorded as `MergeUndone` (open question 2 of the ADR);
     a merge into `main` by a person is never rolled back.
5. The task goes back into the pool queue at its old position (`AddedToPool` if it had left it).

Several rollbacks stack: each one masks from its own anchor. Rolling back a rollback is a new rollback to a later
step, not an edit.

## 5. Restore after a crash or a restart

Events are written as the work goes, each in its own transaction (a committed SQLite transaction survives a killed
process; the workspace database uses the default rollback journal today, and nothing here needs WAL), so after a
crash the log has every fact except at most the one that was being written.

On pool start, for every task whose projection shows a step **running**:

1. If its lease in `task_locks` belongs to a live pool (fresh heartbeat), leave it.
2. Otherwise append `RunInterrupted { step, runId, lastEventId }` with actor `restore` and dedupe key
   `interrupted:<runId>:<lastEventId>`, so a second restore does not write it again.
3. **Reconcile side effects** that may have happened without their event: compare the task branch head with the last
   `SliceCommitted.sha`; a newer commit on the branch gets a `SliceCommitted` with actor `restore`. A pool branch merge
   commit `chore: merge task N` without `MergedIntoPoolBranch` gets one. A PR found for the branch without
   `DraftPublished` gets one. The dedupe keys (section 7) make this safe to repeat.
4. The task stays in the queue. Its next run reads the **resume point** projection: it skips finished steps, goes on
   from the last committed slice, and resumes the agent session from `SessionStarted` if the session still exists.
   An interruption does not count as a retry unless the same step was interrupted twice in a row (today's
   `UsageLimitRestart` and D-037 rules stay).

This replaces `checkpoint.json` once the resume point projection is live (a late slice); until then the checkpoint
file stays the source and the events only mirror it.

## 6. Import of existing data

One import, run by `autopilot events import` and by the first app start after the slice that ships it. It never
changes or deletes old rows.

| Old source | Events |
|---|---|
| `tasks` | `TaskCreated` at `created_at`; `TaskClosed` at `closed_at` |
| `task_history` | by kind: created → (skip, from `tasks`), updated → `TaskEdited`, labels → `LabelsChanged`, triage → `TriageVerdict`, gate → `GateVerdict`, draft → `DraftPublished`, closed → `TaskClosed`, reopened → `TaskReopened`, split → `TaskCreated` of the children; other kinds → `LegacyHistory` with the text |
| `task_comments` | `CommentAdded` |
| triage files (`<id>.json`, `.base`) | `TriageVerdict` with textHash and baseCommit |
| `pool_items` | `AddedToPool` with position |
| `pool_parked` | `Parked` |
| `pool_task_failures`, `pool_agent_failures`, `pool_park_reviews` | `RetryCounted`, `AgentFailed`, `ParkReviewed` |
| `pool_decisions` | `MasterDecision` (+ `QuestionAnswered` for kind answer); `reverted_at` → `DecisionReverted` |
| `pool_task_notes` | `NoteLeft` |
| `agent_runs` | `StepStarted` / `StepFinished` by role → step (triage → Triage, implementer → Build, reviewer → Review, gate → Approve, verify → Verify) |
| `runs` | `GateVerdict`, `PersonDecided` |
| `pool_integration_merges`, run events `TaskMerged` | `MergedIntoPoolBranch` |
| run events `TaskParked`, `PersonApproved`, `PersonRejected` | `Parked`, `PersonDecided` |
| open `checkpoint.json` files | `SessionStarted`, `SliceCommitted` |

Rules:

- Actor `import`; `data.source` names the table and row id; dedupe key `import:<table>:<id>`, so running the import
  again adds nothing.
- Events of one task are appended in time order; where two sources tell the same fact (a merge in
  `pool_integration_merges` and in `pool_run_events`), the natural dedupe key (`merge:<branch>:<sha>`) keeps one.
- Old step and stage names are mapped with the task 635 aliases.
- When the import ends it writes `workspace_settings.task_events_imported = <time>`. Writers dual-write from the
  slice that adds them, so nothing that happens after the import is lost.
- After the import, a check folds every task and compares the step strip and Inbox with the old derivation; the
  differences are written to a report for the owner, not fixed silently.

## 7. Idempotency

- **Dedupe key per fact.** A writer sets `dedupe_key` when the fact has a natural identity:
  `agent-run:<id>:started` / `:finished`, `triage:<textHash>:<baseCommit>`, `slice:<branch>:<sha>`,
  `merge:<branch>:<sha>`, `pr:<url>`, `decision:<id>`, `revert-decision:<id>`, `interrupted:<runId>:<lastEventId>`,
  `import:<table>:<id>`. The insert is `INSERT ... ON CONFLICT DO NOTHING`; `Append` then returns the existing row, so
  the caller does not care whether it was the first write.
- **Events with no natural identity** (a person adds a label) have no dedupe key; they are written once by the
  request that makes them, inside its transaction.
- **Expected seq.** A writer that decides from the task's state (park after the third failure, rollback) passes the
  `seq` it read; a concurrent append makes its insert fail and it decides again.
- **Projections apply each event once**: the cache row keeps `last_event_id` and skips anything at or below it.
  A fold from zero gives the same result as the incremental update; a test checks that for every projection.
- **Side effect first, then event**, with the side effect's own id in the dedupe key, and restore reconciles the gap
  (section 5). An event is never written before its side effect is done.

## 8. The smallest first slice (slice 2)

Goal: the step strip of a task is folded from events, behind the current derivation, with no change for tasks that
have no events. Nothing old is removed and nothing is imported yet.

1. Migration `021-task-events.sql`: the `task_events` table and its indexes (no `task_state` cache yet).
2. `TaskEventStore` in `src/Autopilot.Core/Tasks`: `Append` (seq, dedupe key, same transaction overload),
   `Read(taskId)`, `ReadSince(id)`. `TaskEvent` record and the event kind names as constants.
3. Dual-write of the step events from the pool and pipeline, next to the writes that exist today: `StepStarted` /
   `StepFinished` (from `AgentRunStore` start and end), `TriageVerdict`, `GateVerdict`, `DraftPublished`,
   `MergedIntoPoolBranch`, `Parked`, `TaskClosed`. Each with its dedupe key.
4. `StepStrip.Fold(events)` in Core: the nine steps with state and chips, rollback masking and old-name aliases
   included (pure, no I/O).
5. Web: `PipelineSteps.CardOf` and `PipelineLiveSteps.StagesOf` use the fold when the task has step events, and the
   current derivation otherwise. A shadow check logs (does not show) when both exist and disagree.

Tests (xUnit, in `tests/Autopilot.Core.Tests` and `tests/Autopilot.Web.Tests`):

- **Store**: appends get seq 1, 2, 3 per task; the same dedupe key twice keeps one row and returns it; a stale
  expected seq fails; an unknown kind reads back as raw; nothing in the store class updates or deletes (a test that
  scans its SQL for `UPDATE` / `DELETE`).
- **Fold**: one test per step state (waiting, running, passed, failed, needs a person) for each of the nine steps;
  a merged task shows Merge passed in green, a waiting draft shows needs a person, not red (task 623); a
  `StepRolledBack` to Build masks Build and later events but keeps Triage passed; `RunInterrupted` turns running into
  waiting; old names `Implement`, `Verify dev` fold into Build and Verify.
- **Dual-write**: a pool run of a fake task with the existing test doubles writes the expected kinds in order; a
  repeated agent run end writes no second `StepFinished`.
- **Restore**: a `StepStarted` with no finish and no live lease gets exactly one `RunInterrupted`, also when restore
  runs twice.
- **Web**: for a set of fixture tasks the card folded from events equals the card the current derivation draws.

## 9. Later slices

3. Import of old data (section 6) and the comparison report.
4. Inbox and counters from the `task_state` cache; `InboxAsync` reads it.
5. Pool queue from events; `pool_items`, `pool_parked`, `pool_task_failures`, `pool_agent_failures`,
   `pool_park_reviews` stop being written.
6. Rollback command in CLI and UI (after the owner answers open questions 1 and 2).
7. Resume point from events; `checkpoint.json` stops being written.
8. History tab renders events; `task_history` stops being written.
9. A new ADR drops the old tables once nothing reads them.
