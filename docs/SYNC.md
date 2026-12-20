# Sync: push task events to another system

When a task changes here, Autopilot can run a command of your own and give it the event as JSON on standard input.
No API client is built in: the other team writes a small script.

## Config

Per project, in `autopilot.json`. Off when `sync.onChange` is absent.

```json
{
  "sync": {
    "onChange": {
      "command": "node scripts/sync-comment.js",
      "events": ["queued", "started", "pull-request", "needs-human", "merged", "done", "failed"]
    }
  },
  "passEnvironment": ["TRACKER_URL", "TRACKER_TOKEN"]
}
```

Only a task that has an external id (set when the task came in from another system) and an event listed in `events` runs
the command. Other tasks and events start nothing.

## Payload

One JSON object on standard input, once per event:

```json
{
  "taskNumber": 42,
  "externalId": "PROJ-123",
  "event": "needs-human",
  "state": "needs-human",
  "title": "Add CSV export",
  "branch": "autopilot/42",
  "pullRequest": "https://example.com/pr/9",
  "reason": "Which delimiter should the export use?",
  "idempotencyKey": "9f2c...64 hex characters",
  "time": "2026-12-03T10:15:00+00:00"
}
```

- `pullRequest` is null until there is one. `reason` is the short reason or question for `needs-human`, otherwise it may be null.
- `idempotencyKey` is the same for the same project, task, event and details. Use it in your script to ignore a
  repeat. Autopilot itself sends a key at most once after a success, also across a restart.
- Exit code 0 means delivered. Any other exit code, or no exit within the timeout (10 seconds, then the command is
  killed), is a failed delivery.

## Delivery

- Every event is written to a persistent outbox (`sync-outbox` in the project's Autopilot folder) before the command
  runs, so nothing is lost when the pool restarts. Pending items are delivered after the restart.
- A failed delivery is retried with backoff: after 5 s, 30 s, 2 min and 10 min (5 tries). The waits run beside the pool;
  the pool never waits for the command.
- A failing command sets one warning on the project and **one** Inbox entry ("The sync command is failing"), not one per
  event. A later successful delivery clears it.

## See the deliveries

- `autopilot sync log [--limit N]` lists the last deliveries: time, event, task, exit code and result
  (`delivered`, `pending` or `failing`).
- The project Settings page, under advanced settings, shows the same list ("Sync deliveries").

## Example script: a comment in another tracker

`scripts/sync-comment.js`, run as `node scripts/sync-comment.js`. It reads the payload and posts a comment on the issue
named by `externalId`. The tracker address and token come from `passEnvironment`.

```js
const chunks = [];
process.stdin.on('data', c => chunks.push(c));
process.stdin.on('end', async () => {
  const e = JSON.parse(Buffer.concat(chunks).toString('utf8'));
  const lines = [`Autopilot: task #${e.taskNumber} is ${e.event} (${e.title})`];
  if (e.pullRequest) lines.push(`Pull request: ${e.pullRequest}`);
  if (e.reason) lines.push(`Needs you: ${e.reason}`);
  lines.push(`ref: ${e.idempotencyKey}`);
  const res = await fetch(`${process.env.TRACKER_URL}/issues/${encodeURIComponent(e.externalId)}/comments`, {
    method: 'POST',
    headers: { 'content-type': 'application/json', authorization: `Bearer ${process.env.TRACKER_TOKEN}`, 'idempotency-key': e.idempotencyKey },
    body: JSON.stringify({ body: lines.join('\n') })
  });
  process.exit(res.ok ? 0 : 1);
});
```

## Built-in write-back instead of a script (`sync.writeBack`)

For a tracker Autopilot has a connector for, no script is needed: `sync.writeBack` maps the same events to a comment
template, a tag and a state on the task's tracker item. It is off by default, has a `preview` mode that records what
would be written and sends nothing, keeps its own outbox (`write-back-outbox`) with the same retries, and puts every
write on the task's history. `autopilot sync write-back` lists the last ones. The settings and the rules are in
[AZURE-DEVOPS.md](AZURE-DEVOPS.md#comments-on-the-work-item-at-task-events-syncwriteback) and ADR 0073. Azure DevOps
is the first connector; for another tracker the write stays pending with the reason until its connector exists, so use
`sync.onChange` there. Both can be on at once.

## Tracker states in one place (`sync.writeBack.states`)

`sync.writeBack.states` names the in-progress and the done state of the tracker item once: `started` (alias `inProgress`),
`done` and `doneOn` (`pull-request`, `merged` or `released`, default `released`). It fills the `state` of the `started` event
and of the `doneOn` event, so it needs `mode` `preview` or `on` and uses the same outbox, preview, retries and history as
`events`. A `state` written by hand in `events` wins. It moves an item forward only. Azure DevOps uses it; GitHub ignores it.
Details and the `stateMap` conflict are in [AZURE-DEVOPS.md](AZURE-DEVOPS.md#one-setting-for-the-in-progress-and-done-states-syncwritebackstates)
and ADR 0135.

## Security notes

- The command is **trusted configuration**. It runs with the permissions of the user that runs Autopilot. Only the
  owner of the project sets `sync.onChange`; never copy it from a task, a comment or an untrusted repository.
- The command's environment is the small `ChildEnvironment` allow-list plus the variables named in the project's
  `passEnvironment`, and nothing else. `ANTHROPIC_*` variables, tokens and other secrets that are not listed are not
  passed.
- The payload holds the task title, branch, pull request link and the reason or question. Do not send it to a place
  that should not see these.
- The command's output is not stored in full: only the exit code and a short error line appear in the log.

## Task lifecycle events and automations (ADR 0110)

Every change of a task is written once into the project's event log, `task-events/` in the project's folder of the workspace
(the file outbox of ADR 0033, one JSON file per idempotency key). It is written for every task, with or without an external id,
and a replay (restart, second tick, second `task close-merged`) records nothing new. Writing never stops the change that caused it.

| Event (automation kind) | Written when | Extra fields |
|---|---|---|
| `imported` (`task-imported`) | an intake, a tracker import or `task add` creates the task | none |
| `triaged` (`task-triaged`) | triage stores a verdict; again for a changed text | `verdict`, `risk` |
| `queued`, `started`, `pull-request`, `needs-human`, `merged`, `done`, `failed` | the pool raises the 0033 event | `branch`, `pullRequest`, `reason` (needs-human, failed) |
| `parked` (`task-parked`) | the pool parks the task | `reason` |
| `released` (`task-released`) | the task's work is in the base branch (`MergedTaskCloser`) | `commit`, `baseBranch`, `branch`, `pullRequest` (final pull request, when known), `mergedPullRequest` (optional: the merged pull request that was the evidence, ADR 0121) |
| `closed` (`task-closed`) | the task is closed | `reason`: `released`, `by-person` |
| `labelled` (`task-labelled`) | a label was added | `label` |
| `run-failed` (`task-run-failed`) | an implementer step ended without success | `result` |
| `pool-run-finished` | a pool run finished (no task) | `result`, `pullRequest`, `integrationBranch` |

Every record has `id` (the idempotency key), `event`, `at` (UTC), `project`, and for a task event `taskNumber`, `title`,
`source` (`github`, `azure-devops`, `local`), `externalId` and `labels`. Fields without a value are left out. `released` is written
before `closed(released)`.

A prompt automation waits for a kind with `schedule add --on-event task-released`, optionally narrowed with `--source github`,
`--reason by-person` and `--label bug` (for events other than `task-labelled` the label must be among the task's labels). The
run gets the facts at the top of its prompt (task, external id, commit, pull request, ...). Each automation handles an event once:
its once-only key `event:<id>` is kept in the schedule store, so two automations never block each other and a second tick fires nothing.

### Released check (ADR 0110, section 4; task 900)

`released` and `closed(released)` are written by the built-in released check, which runs Autopilot's own code (no agent run, no
model cost): on every `autopilot schedule tick` (the UI process starts a tick every five minutes, and the OS scheduler may too) and
right after `autopilot pool integration merge`. It fetches the base branch (at most about every five minutes; the merge forces it),
calls `MergedTaskCloser` and closes each task it finds. The rule is the one of `task close-merged`: the task's branch tip is in
`origin/<base>`, the gate passed, and the task is not parked, queued or running. The schedule `close-merged` that ran the CLI through an
agent is no longer created; `autopilot doctor` warns about an existing one and prints the command that removes it.

Since ADR 0121 a task is also released when a pull request titled `#<task number> ` (number, one space) was merged into the base
and none with such a title is still open; the pull request address goes into `mergedPullRequest` of the `released` event, into the
history and into the close comment, and `commit` is its merge commit when known. The lookup is one `gh pr list --state all --base
<base>` call per fetch, and only for a project with a GitHub remote. If `gh` or the network fails, the check uses the git rule alone
and prints one line saying so. `task close-merged --dry-run` prints the pull request it found for each task.

## Write-back of lifecycle events to the source (ADR 0110, section 3)

The built-in automation `source-writeback` (no agent run, row on the Automations page with its last run, every 15 minutes) reads
the event log of the last 7 days and applies the rules of `sync.writeBack.events` for the events the log alone holds: `imported`,
`triaged`, `parked`, `released`, `closed`. The seven pool events are written back by the pool as before. Rules live only in the
project settings, never in an automation, so an agent cannot create a write to a tracker (ADR 0005).

```json
{ "sync": { "writeBack": { "mode": "preview", "events": { "released": {
  "comment": "Done in {pullRequest}, merged to main.", "close": "completed", "source": "github" } } } } }
```

- A rule gets `close` (`completed` or `not-planned`; GitHub only, Azure DevOps uses `state`), and the filters `source` (`github`,
  `azure-devops`) and `reason`. More placeholders: `{commit}`, `{baseBranch}`, `{integrationBranch}`.
- `github:owner/repo#N` goes to `gh` (comment with a `ref:event:<key>` line, then close), only for the repository of
  `intake.github.repository`; a closed issue gets no write. An Azure DevOps work item goes through the existing client.
- More placeholders: `{summary}` (what was done, from the run's self-review), `{testing}` (the tests that prove it, one paragraph
  each) and `{files}` (files of the released commit). They are filled for `released` events and empty when not known.
- **The final comment** (ADR 0138): `sync.writeBack.finalComment` gives a `released` item one built-in comment with what was done,
  the pull request, the commit, the changed files and how to check, one paragraph per line. `mode` is `off` (default), `preview`
  or `on`; `language` is `en` (default), `pl`, `uk` or `ru`; `signature` is `none` (default: no mention of the tool, an agent or
  its internals, and no marker line on Azure DevOps) or `autopilot` (adds "Written by Autopilot"). It applies when the project's
  `released` rule has no comment of its own; the tag, state (also the one `states.doneOn` sets when it is `released`) and close of that rule (when `sync.writeBack.mode` is on) go in the
  same write, after the comment. The `source-writeback` automation sends it; it is stored once per task and commit, so a rerun, a
  restart or a second `close-merged` adds no second comment. A comment with a secret-looking string is refused.

  ```json
  { "sync": { "writeBack": { "mode": "on", "events": { "released": { "state": "Resolved" } },
    "finalComment": { "mode": "on", "language": "en", "signature": "none" } } } }
  ```
- A task with no external id, or from another source, is skipped once and the run's report says why. A failed write shows in the
  run's report (the run counts as failed), is tried again on the next run and given up after three tries; the task history says so.
- `intake.github.closeOnMerge: true` is read as `mode: on` with the rule above (when the project has no `released` rule of its
  own) and, when the project has no `pull-request` rule, with the rule `pull-request` = comment `Work started: {pullRequest}.` for
  GitHub sources, so the issue also gets a comment when the task's pull request opens (ADR 0213); the Settings page writes the new keys when its mode is saved. Off by default for every project; `preview` stores the exact
  text and sends nothing.

### The triaged comment (ADR 0137)

After triage the tracker item can get one comment with how the task was understood, what is planned and how to test it:

```json
{ "sync": { "writeBack": { "mode": "on", "language": "en", "events": { "triaged": {} } } } }
```

- An empty `triaged` rule writes the built-in text ("How we understand the task", "What we plan to do", "How to test"; a
  needs-human item gets its question instead of the plan). Give the rule a `comment` to use your own text with the placeholders
  `{understanding}`, `{detailedDescription}`, `{plan}`, `{testing}`, `{acceptance}`, `{verdict}`, `{risk}` and `{reason}`; a list is one line per item.
- `language`: `en` (default), `pl`, `ru`, `uk`. `signature`: `none` (default) or one first line; with `none` the comment does not
  name a tool or an agent, and only the small `ref:` line stays. `onlyVerdict`: `agent-ready`, `needs-human` or `both` (default).
- The same result is written once, also after a restart; a changed result adds one new comment. A tracker error leaves triage done
  and the write pending. `preview` shows the text on the task history and sends nothing.
- Migration: a project with no `sync.writeBack` in its settings keeps the old fixed Azure DevOps triage comment. A project that sets
  it, `mode: off` too, no longer gets that comment: only this rule writes (the triage tag is still set).
- `language` and `signature` here belong to the `triaged` comment only. The final comment on `released` has its own
  `finalComment.language` and `finalComment.signature`; the two do not inherit from each other. `{testing}` is shared: how to
  test for `triaged`, the tests that proved the change for `released`.
- When triage judged the item's own text as poor, the built-in comment ends with "Detailed description (by Autopilot
  triage)": what is asked, what the code shows, the expected behaviour and open points. The work item's Description is never
  changed (ADR 0156).
- The triage result may carry `understanding`, `plan` and `testing`; without them the reason, the slice titles and the acceptance
  tests are used.
