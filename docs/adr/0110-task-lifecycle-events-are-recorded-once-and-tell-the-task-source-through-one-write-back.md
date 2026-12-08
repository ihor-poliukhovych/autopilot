# 0110. Task lifecycle events are recorded once and tell the task source through one write-back

## Status

proposed

## Date

2026-12-08

## Context

Task 895, the base of tasks 897, 898, 900 and 902. The flow "an outside request becomes a task, the pool works it, the
work is released, the source is told" is the same for every project and every task source. Today its pieces exist but
do not join up. What exists on main:

- **Events and outbox (ADR 0033).** Seven task events (`queued`, `started`, `pull-request`, `needs-human`, `merged`,
  `done`, `failed`, in `SyncEvents`) are raised by the pool for a task that has an external id. Each gets an
  idempotency key (project, task, event, details) and goes to a persistent outbox (`SyncOutbox`) of the project's
  Autopilot folder, then to the `sync.onChange` command. `merged` means merged into the pool's integration branch,
  not into the base branch; `done` is raised at the same moment.
- **Write-back (ADR 0073, task 272, PR #272).** `sync.writeBack` (`mode` off/preview/on, one rule per event with a
  `comment` template, a `tag` and a `state`) is delivered by `TrackerWriteBackService` to an
  `ITrackerWriteBackConnector` with one method, `ApplyAsync(TrackerWriteBackAction)`. The only implementation is
  `AzureDevOpsWriteBackConnector`. ADR 0073 says the connector has "no call that deletes, closes or reassigns".
- **GitHub close (ADR 0089).** `intake.github.closeOnMerge` makes `GitHubIssueCloseOnMerge` comment
  "Done in <PR>, merged to main." and close the issue with `gh`. It is called straight from `MergedTaskCloser`, not
  through the outbox, the preview mode or the connector, so it has no preview, no retry and no audit entry other than
  one history line.
- **Release (task 623).** `MergedTaskCloser` closes a task whose branch tip is an ancestor of `origin/<base>`. It runs
  only from `task close-merged`; the automation that calls it (`docs/schedules/close-merged.md`) is an agent prompt
  once a day, so a git check costs a model run and a task can wait a day.
- **Automation events (task 585).** `ScheduleEventKinds` has `task-labelled`, `pool-run-finished`, `task-run-failed`.
  `WorkspaceScheduleEventSource` rebuilds them on each tick from the task history and the run tables; they are not in
  the outbox and are not the events of ADR 0033.
- **Intake (ADR 0101, ADR 0016).** `github-intake` imports, triages and, in Autopilot mode with the pool master on, lets
  the master decide pool entry (decision kind `intake-entry`). Azure DevOps has its own import. The top-level
  `autoQueue` setting (`enabled`, `maxRisk`) is parsed and validated and has no effect yet (ADR 0016, `docs/ROADMAP.md`).

Three events the flow needs have no record at all: a task was imported, triaged (with the verdict), released, closed
and why, and parked. The person has answered the open question of task 895: build on ADR 0033 and 0073 (one outbox,
one `sync.writeBack` key, one connector interface), add the events and an opt-in close action, and say what of 0073 is
replaced.

## Decision

**One event model, one outbox, three kinds of subscriber.** A lifecycle event is recorded once in the project's outbox
(the 0033 store, extended), whether or not the task has an external id, and then delivered to its subscribers. The
subscribers are the `sync.onChange` command (0033, unchanged), the write-back (0073, extended) and prompt automations
(0055/0101, now fed from the same record).

### 1. Events

Canonical name, and the automation kind `task-<name>`. The seven names of ADR 0033 do not change, so settings and
stored automations keep working. Common payload of every event: `id` (the idempotency key), `event`, `at` (UTC),
`project`, `taskNumber`, `title`, `source` (`github`, `azure-devops` or `local`, read from the external id or its
absence), `externalId` (may be empty), `labels`.

| Event | New | Written when | Extra payload |
|---|---|---|---|
| `imported` | yes | an intake (GitHub, Azure DevOps) or `task add` creates the task | none beyond the common part |
| `triaged` | yes | triage stores a verdict; again when a changed text is re-triaged | `verdict` (`agent-ready`, `needs-human`, ...), `risk` |
| `queued` | no | the task enters the pool (also when it comes back) | `by` (`person`, `master`, `auto-queue`) |
| `started` | no | an implementer run starts | `branch` |
| `pull-request` | no | a task pull request opens | `branch`, `pullRequest` |
| `needs-human` | no | the task waits for an answer | `reason` |
| `merged` | no | the task is merged into the integration branch (not the base branch) | `branch`, `commit`, `integrationBranch` |
| `done` | no | same moment as `merged`; kept for the 0033 contract, no new use | as `merged` |
| `failed` | no | a run failed and the task is not retried at once | `reason` |
| `parked` | yes | the pool parks the task | `reason` |
| `released` | yes | the task's work is in the base branch (section 4) | `commit`, `baseBranch`, `branch`, `pullRequest` (the final pull request into the base branch, when known) |
| `closed` | yes | the task is closed | `reason`: `released`, `by-person`, `split`, `duplicate` |

Key: project, task, event and the event's own identity (`imported`: external id; `triaged`: verdict and a hash of the
text; `released`: commit; `closed`: reason; the others as in 0033). A key is written at most once, also after a
restart, so a replay (restart, a second tick, a second call of `task close-merged`) records nothing new.

The three events of task 585 join the model: `task-run-failed` becomes the alias of `task-failed` (a stored automation
keeps its kind, no migration); `task-labelled` is recorded from the label history with the label as its detail;
`pool-run-finished` is the one project event without a task. `WorkspaceScheduleEventSource` is replaced by a reader of
the outbox; the once-only key of an automation run stays `event:<id>` in the schedule store.

**Flow order for one task:** `imported`, `triaged`, `queued`, `started`, `pull-request`, then zero or more
`needs-human`/`failed`/`parked`, then `merged` (and `done`), later `released`, then `closed(released)`. `released` is
written before `closed`; a person who closes a task earlier gives `closed(by-person)` and no `released`. An event is
written in the step that causes it, in the same transaction or call as the state change where there is one, so no
event describes a change that did not happen.

### 2. Subscriptions

A subscription is: an event, filters, an action. Filters: `source`, `label` (as `task-labelled` has today), `reason`
(for `closed`, `parked`, `failed`). An empty filter matches all.

- Action `prompt`: an agent run with the event's facts at the top of the prompt. This is today's automation; the
  automation record gets the filters.
- Action `writeback`: no agent. It applies a write-back rule (section 3) to the task's source item.

`prompt` subscriptions are automations (the schedule store, as now). `writeback` subscriptions live only in the
project settings, under `sync.writeBack.events` (the 0073 key, extended with the new events and the filters), because
settings are out of the agent's reach (ADR 0005) and a write to a tracker must not be creatable by an agent. The
Automations page lists them read-only as built-in rows. An automation cannot carry a `writeback` action.

### 3. Source write-back

`sync.writeBack` stays the only place; its modes `off` (default), `preview` and `on`, its outbox, retry, audit and
secret refusal of ADR 0073 are unchanged and now cover the new events. A rule gets two parts:

- `close`: `completed` or `not-planned`, optional. For GitHub it closes the issue with that reason. For a tracker that
  has no generic close (Azure DevOps) the rule uses `state` with the tracker's own state name; `close` there is refused
  as a settings error.
- `filter`: the `source` and `reason` filters of section 2.

`TrackerWriteBackAction` gains the optional close part and `ITrackerWriteBackConnector` gains `CanClose`. The connector
is found by the task's source and external id: `github:owner/repo#N` goes to a new GitHub adapter that uses the `gh`
CLI the person is signed in with, arguments as a list, no token read (as ADR 0089); an Azure DevOps work item goes to
the existing `AzureDevOpsWriteBackConnector`. Each adapter writes only to its configured repository or project. A
closed item gets no write and a finished item is never moved (0073). The comment carries the idempotency key in its
`ref:event:<key>` line, so a reopened and re-released item is not commented twice for the same key.

The `{pullRequest}` placeholder of a `released` event is the final pull request into the base branch; the other
placeholders of 0073 stay and the payload fields `commit`, `baseBranch` and `integrationBranch` become placeholders
too. A comment template is the owner's text; nothing is added from the item.

**What a person keeps.** Merging the final pull request into the base branch stays with a person (`merge.by: human`).
Any write-back to a tracker is `off` until a person sets the mode for that project; for a public tracker (a GitHub
repository) the first mode to try is `preview`, which stores the exact text and sends nothing.

### 4. Release detection without a model

A built-in automation of kind `released-check`, one per project, runs Autopilot's own code (as `github-intake` does,
ADR 0101): it runs on every `schedule tick` and right after `pool integration merge`. One run: fetch the base branch
(not more often than every five minutes), call `MergedTaskCloser.FindAsync`, and for each task found write `released`
and then close it with `closed(released)`. The rule of task 623 is unchanged: the task's branch tip is an ancestor of
`origin/<base>`, the gate passed, and the task is not parked, queued or running. It costs no agent run and appears on
the Automations page with its last run. `task close-merged` stays for a person and calls the same code.

### 5. From intake to the pool: `autoQueue`

The per-source setting `intake.github.autoQueue` and the same key in the Azure DevOps import block, values `off`,
`agent-ready` and `master`:

- `off`: imported tasks stay in the backlog until a person queues them.
- `agent-ready`: a task whose triage verdict is `agent-ready` and whose risk is at most the top-level
  `autoQueue.maxRisk` is queued without a model run; `queued` is written with `by: auto-queue`.
- `master`: the pool master decides for each agent-ready task (ADR 0101, decision kind `intake-entry`, with Undo).

The top-level `autoQueue` (`enabled`, `maxRisk`) stays and becomes the project-wide guard: a source setting other than
`off` has no effect while `autoQueue.enabled` is false, and the check says so. A source block without the key keeps
today's behaviour (the master decides in Autopilot mode with the pool master on, nothing joins otherwise), so nothing
changes until a person sets the key. Auto queue never merges into the base branch.

### 6. What this ADR replaces, and how it migrates

ADR 0073 is not superseded as a whole: its outbox, modes, preview, audit, secret refusal and retry stay. It is
replaced in these parts (its status stays `accepted`; a record is not edited):

- "has no call that deletes, closes or reassigns": a close (and only a close) is now allowed, per rule and per
  adapter. Delete and reassign stay excluded.
- "The seven events of ADR 0033": the list is the twelve of section 1.
- "Only a task with an external id is written back" stays for write-back; the outbox record itself is written for
  every task.

ADR 0033 is extended, not replaced (the seven names, the key and `sync.onChange` do not change). ADR 0089 and
`intake.github.closeOnMerge` are replaced by the default GitHub rule:

- `closeOnMerge: true` is read as `sync.writeBack.mode: on` for GitHub sources with the rule
  `released` = comment `Done in {pullRequest}, merged to main.` and `close: completed`, unless the project has its own
  `released` rule. The text is the one of ADR 0089; the setting is shown as deprecated and the settings page writes the
  new keys. Remove the key one release after the event is live.
- An issue that already has the `GitHub issue #N commented and closed` history line of the old code is not written to
  again (the adapter finds it closed).
- `MergedTaskCloser` loses its `GitHubIssueCloser` and the `closeOnMerge` call; closing a task only writes events.
- The agent prompt automation `close-merged` and its template ("Close merged tasks", `docs/schedules/close-merged.md`)
  are replaced by `released-check`. On the first start of a project's UI process, an existing `close-merged` automation
  is switched off and `released-check` is added; the person can delete the old row.
- The three automation events keep their kinds (section 1). `sync.onChange` stays as it is.

### 7. Follow-up tasks

- #897: the event model and the outbox record (sections 1 and 2), the reader that feeds prompt automations and the
  filters.
- #898: the `writeback` action, the `close` part, the GitHub adapter and the `closeOnMerge` migration (sections 3
  and 6); depends on #897.
- #900: the `released-check` built-in automation (section 4); depends on #897.
- #902: `autoQueue` per source (section 5).
- #896 is the parent of these.

## Consequences

Good: one record of what happened to a task, replayable and the same for any source; the tracker comment and the close
use the preview, retry, audit and secret checks that 0073 built, instead of a second path for GitHub; a release is
seen within one tick for no model cost; the owner decides per project whether a public tracker is written to.

Bad: the outbox now records events for tasks that have no external id, so it grows faster and needs a retention rule;
`merged` and `done` stay as two names for one moment; the GitHub adapter is a second connector to keep, and `gh` must
be signed in for write-back to work; a project that used `closeOnMerge` gets its comment at `released`, which can be a
few minutes later than the old close; the tick now fetches the base branch.

## Alternatives considered

- Replace 0033 and 0073 with one new design: a cleaner model but breaks stored settings and automations, and the
  person chose to extend them.
- Let an automation carry the `writeback` action: one place for subscriptions, but an agent that may create
  automations could then write to a public tracker, against ADR 0005.
- Keep `closeOnMerge` as a separate path and only add the events: no migration, but two write paths with different
  preview, retry and audit.
- Keep release detection as a daily prompt: no code, but a model run per check and up to a day of delay.
- Rename the seven events to `task-queued` and so on in settings: nothing gained and every stored `sync` block breaks;
  the `task-` form is only the automation kind.

## Open questions for the owner

- Where the event record lives: the file outbox of 0033 (recommended: one store, restart-safe, already tested) or a
  workspace database table beside the schedule store (easier to query for the UI). Task 897 decides inside this ADR's
  contract.
- Whether to retire `done` now (recommended: keep it until `sync.onChange` users are asked, it costs nothing).
- How long outbox records are kept (recommended: 90 days for delivered ones).
- Whether `agent-ready` auto queue should also be allowed when the pool master is off (recommended: yes, it is the
  point of the option) and whether `maxRisk` should default to `low` as today (recommended: yes).
- Whether the first release of the GitHub adapter should refuse `mode: on` for a repository without a prior `preview`
  entry in the audit (recommended: no, `preview` is advice, not a gate).
