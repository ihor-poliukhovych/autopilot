# The pool, unattended runs and the integration branch

The pool is the queue of tasks the agent works through. By default it works one task at a time,
asks a person when a task needs a decision, and sends every task to its own draft PR. This page
describes the settings that change that: running without a person watching, several agents at
once, a pool master that answers questions, a budget, a schedule, and an integration branch.

Nothing here lets the agent or the pool merge into your base branch. A person always merges.

## Settings

They live in the project's `autopilot.json` under `pool`, in the Pool page of the web UI, and in
`autopilot pool settings`. The pool level wins over the project's `trust`, which stays the default.

```json
"pool": {
  "unattended": false,
  "master": { "enabled": true, "model": null, "maxDecisions": 100, "decisionWindowHours": 6 },
  "onFailure": { "retries": 1, "then": "park", "pauseMinutes": 30 },
  "alwaysAsk": ["secrets", "stored-data", "contracts", "paid", "settings", "rules"],
  "budget": { "maxAgentRuns": null, "stopAtUsagePercent": 80, "taskRuns": 8, "taskHours": 24 },
  "retry": { "continue": true },
  "concurrency": 1,
  "overlap": "off",
  "serialPaths": [],
  "integration": { "enabled": true, "branch": null, "baseBranch": null, "finalPr": "draft", "verify": "changed" }
}
```

| Setting | Meaning |
| --- | --- |
| `unattended` | The pool never waits for a person. `pool run --unattended` turns it on for one run. |
| `autoStart` | Default true. In Autopilot mode a task the intake, `autopilot pool add` or a person puts into the pool starts a pool run when none is alive and the pool is not paused (`pool add` prints that a run started or why none did, ADR 0276; with Autopilot mode and the pool master on, the GitHub intake also lets the master review its needs-human tasks after triage and offers every agent-ready task to the pool decision): unattended, with the limit and stop time of the project's schedule (the stop time is its next occurrence; no schedule means no limit and no stop time). The run's timeline says "auto-start after task N was queued". See ADR 0204. |
| `master` | The pool master: a read-only `claude -p` run that answers needs-human questions and classifies failures. Only used when the pool is unattended. |
| `master.maxDecisions`, `master.decisionWindowHours` | The master makes at most `maxDecisions` decisions (default 100) in any `decisionWindowHours` (default 6, 1 to 168), a sliding window kept across runs. Only a real decision counts. At the limit a task is not parked: it stays queued, shows "waits for the pool master's decision window" in the Pool group, and goes on when the window has room; an unattended run with nothing else to do waits for it, never past `--until` (ADR 0045). The old key `maxDecisionsPerRun` still counts as the limit while a file has it. |
| `master.answerHumanQuestions` | Old place of Autopilot mode; do not set it. The mode is one switch for the whole workspace, in the site header of the web UI (`pool.autopilotMode` in the workspace database, D-038). This key counts only while that switch was never set, and the pool moves it there and removes it when it starts. |
| `master.stayHuman` | Categories that always stay with a person in Autopilot mode. Default in Autopilot mode: `["secrets", "paid"]`; with the mode off the default is all six (`secrets`, `stored-data`, `contracts`, `paid`, `settings`, `rules`). A list you write is used exactly as written in both modes. The effective list is shown in Settings and by `GET /api/autopilot-mode`; `autopilot doctor` warns when it covers more than secrets and paid in Autopilot mode (ADR 0214). |
| `selfCheckMinutes` | How often the pool checks itself while Autopilot mode is on, in minutes. Default 20, at least 5. Each check writes one `SelfCheck` pool event ("Self-check: ok/warning/problem. ..."); a problem shows as a banner on the Pool page. The check only reads. |
| `taskSignalNoCommitHours` | After how many hours without a new commit a running task gets a `no-commit` task signal. Default 3, at least 1. Task signals are written by the self-check with Autopilot mode on or off (ADR 0054); `autopilot pool signals` lists them. The signals show in the "Waiting for you" tile of the Pool card ("#101, 2 signals in the Inbox"); the tile links to the Inbox also when its count is 0 but signals exist. |
| `onFailure` | A task that failed for its own reasons is tried again `retries` times with the master's notes, then parked. `pauseMinutes` is how long an infrastructure failure pauses the pool. `steps` is a table of rows by failure kind (`network`, `usageLimit`, `testFailure`, `goalCheck`, `agentFailure`, `mergeConflict`, `timeout`, `helperFailure`, `transientLock`), each with `retries` (0 to 3) or `waitMinutes`; a kind without a row uses `retries` and `pauseMinutes`, except `goalCheck`, which defaults to 0 retries because the goal check already loops within its caps (D-072). `helperFailure` (a master or triage run without an answer, default 2 retries) and `transientLock` (a file in use by another process or a git lock, default 2 retries) are tried again after 30 s, 2 min (and 10 min), plus jitter, without using the task's retries; `helperFailure`'s `waitMinutes` is the pause when every try failed, and `maxHelperPauses` (default 3) caps those pauses in a row per task before the task is parked for the re-check (ADR 0037). |
| `retry.continue` | `true` (default): a retry starts from the previous attempt's kept branch (`<prefix><id>-attempt-N`, the latest), merged with the current base, and its prompt lists the earlier reviewer and gate findings. If the merge conflicts, an implementer run resolves it and then the build command runs; a failed build is a finding for the next implementer round, and the tests are left to the merge gate (ADR 0069). Only a conflict that stays unresolved makes the retry start clean: the log says so and the kept branch stays (D-065). A usage limit or a lost sign-in during that run ends the attempt without a clean start. `false`: every attempt starts clean. |
| `retry.resumeSession` | `true` (default, needs `retry.continue`): Claude Code keeps the conversation of an implementer run on this machine (`~/.claude/projects`), and an interrupted run is resumed. `false`: nothing is kept, the next run starts a new conversation on the saved code. |
| `triage.concurrency` | Default 3, at least 1. While a pool run works, queued tasks without a valid stored triage are triaged in the background, in queue order, this many at a time. Each triage counts against the budget. Two triages of one task never run at once. A task still untriaged keeps the whole-project path and waits as before. Whatever the mode, the pool triages a task that has no valid triage before it implements it; without a pool master (attended pool) a needs-human result goes to "Needs a person" and no implementer run is reserved. |
| `alwaysAsk` | Topics the master never decides. A question about one of them parks the task. |
| `budget` | `maxAgentRuns` is the most agent runs (implement attempts and master calls) in a rolling 24 hours. `stopAtUsagePercent` is not active: no usage source is connected, so it stops nothing (see "Limits of this version"). `taskRuns` (default 8) and `taskHours` (default 24) are the budget of one task; `null` turns either off. The time a task's gate waits for another task's build and test of the same base does not count against `taskHours` (ADR 0052). See "The budget of one task". |
| `concurrency` | 1 to 4 agents at once. |
| `maxWaitingForYou` | Default 0 (off); a negative number is a config problem. Per project. Above 0, the pool starts no new task while the number of tasks that wait for a person (the "Waiting for you" count of the Pool page: parked tasks, agent failures, questions) is at or above it. The next task stays queued, not parked, and its slot reads "held: waiting for you: N task(s) wait for you (limit L) ..." (wait code `review-limit`, Pool group, so it does not count itself). Tasks that already run finish and merge. The count is read again before each task starts, so queued tasks start in the same run once it falls below the limit; a run with nothing running ends and leaves them queued. See ADR 0048. |
| `maxTasksInFlight` | Default 0 (off); a negative number is a config problem. Per project. With 0 a task keeps its slot through the merge gate, as before. Above 0, the slots count agent steps only: a task in the gate holds no slot, so the next queued task can start its implementer while the gate tests. The cap counts the tasks in flight (holding a slot or in the gate): at the cap no new task starts, even with a free slot, and the queued task's wait text names `pool.maxTasksInFlight` (wait code `in-flight-limit`, Pool group). A task that comes back from the gate for a fix round gets the next free slot before any new task. The Pool page ("In the gate, no slot") and `pool status` list gate tasks apart from the slots. It relies on the machine-wide limit of gate test steps (`gate.maxConcurrentTestSteps`, always on, at least 1). See ADR 0272. |
| `resources` | `maxCpuPercent` (default 75) and `maxMemoryPercent` (default 80), each 1 to 100. While the machine is above either limit the pool starts no further agent: the next task stays queued and its slot reads "machine busy: CPU is over 75%" (or memory). It is looked at again every few seconds and is never marked blocked or parked. The first agent always starts, so a busy machine slows the pool but never stops it. CPU is judged over a short average (the readings of the last 45 s), so one build spike does not hold a task. When CPU first holds a task, the pool log gets one "cpu wait" line with the average, the limit and the top 5 processes by CPU, each with its worktree or "outside the pool"; no new line is written until the CPU has fallen under the limit and holds again. A reading that cannot be taken counts as free. 100 turns a check off. Works on Windows, Linux and macOS. |
| `overlap` | When a task waits for a running one because of its `Paths`: `off` (default), `serial-list` or `strict`. See "Several agents at once". |
| `serialPaths` | The hot files of `serial-list` mode, empty by default. Use it for files that clash without a text conflict, such as numbered migrations. |
| `integration` | See below. |

## The Pool card and "Settings in effect" (task 1257)

The top card of the Pool page ends with its four tiles. A row stands under the tiles only when there is something to do,
with its button at the right: "Release 2.4 has no final PR yet" with "Open the final PR…" (the same condition as before),
"3 drafts wait to be published" with "Publish waiting drafts" (the button only when the publisher can publish), and
"2 pull requests wait for a merge decision" with the win and risk of each (no button). The merge rate ("N merged an hour")
stands beside the estimate at the top right of the card. A self-check problem, or a warning with a target, is a strip at
the top of the card. The sign-in line under the page heading shows only while a sign-in is signed out, at its limit or has an ended plan.

"Settings in effect" holds the calm facts as rows: Pipeline, and after "Stop at usage" a divider and then the release
branches (or the Integration branch) with their merged tasks and final PR link, an Earlier branch only when it is a real
branch, the Publisher ("local, nothing is pushed", "github"), Auto-merge (one line per pull request), Claude sign-ins (one
line per sign-in with its last use, in amber when signed out, at its limit or with an ended plan, and the link to the sign-in settings) and
Last self-check ("4 min ago, ok · next in 16 min"). "Started" and "no integration branch" are no longer shown.

Ages read "just now", "5 min ago", "3 h ago", "5 days ago", never "8356 min ago". An old check right after a run started
is normal (the first check comes after one interval), so its row stays quiet ("5 days ago, ok · next check soon"). It turns
amber ("5 days ago, no check since") only when the run itself has been alive longer than two intervals without a check.

## Models per agent role

Each agent role can use its own model. The keys are in `autopilot.json`. You can also set them in the
Models section of the project Settings page.

| Key | Role |
| --- | --- |
| `roles.triage.model` | Triage, which decides whether a task is ready. |
| `roles.implementer.model` | The implementer, which writes the change. |
| `roles.reviewer.model` | The reviewer, which checks the change. |
| `pool.master.model` | The pool master. |

`null` (the default, "Default" in the Settings page) means the default model of the `claude` CLI.
Another value is either an id from the known model list or another id: at most 100 characters of
letters, digits, `.`, `-` and `_`, with no spaces. The Settings page rejects any other value and
names the key in the message. A change applies after pool restart. The task page shows, next to
each step (Triage, Build, Review and so on), the model the run used (the `model` field of the run's `runs.jsonl`, or "default"
when that field is missing).

## Pool-level override of the project defaults

Five settings can also be stored per project in the workspace database (table `pool_overrides`,
migration 013): `unattended`, `concurrency`, `master.enabled`, `budget.stopAtUsagePercent` and
`integration.enabled`. Each one is optional. A value that is set wins over `autopilot.json` for that
project's pool only; a value that is not set (or a project with no override at all) uses the
`autopilot.json` value. Fields resolve one by one, so an override of `concurrency` leaves the other
four on the project's values. `autopilot.json` itself is never changed by an override.

The web API shows the result. `GET /api/projects/<key>/pool/status` has, under `settings`, the effective
values (`concurrency`, `unattended`, ...), `effective` (for each of the five: `value` and `source`,
which is `pool` or `project`) and `override` (the stored values, `null` when there is no row).
`PUT /api/projects/<key>/pool/settings/override` stores the override (a field left out or `null` is
cleared) and `DELETE` on the same path removes it. Both return the settings view.

Limit of this version: the web API and the resolver (`PoolSettingsResolver`) exist; the pool runner still
reads the project's `autopilot.json` values.

## What the pool master decides

When a task comes back as needs-human and the pool is unattended:

1. Code checks the topic that triage stored for the task (a structured field, `topic`). When it is
   in `alwaysAsk` the task is parked without asking the model, and the reason says so ("Triage says
   the question is about paid, which is always left to a person"). A word such as "settings" or
   "rules" in the task text is not a topic.
   A narrow safety net runs too, for real signals only: a secret value in the text (a private key
   block, a GitHub or AWS token, `password = <value>`), or a task whose expected write paths include
   a sensitive file (`.env*`, key and certificate files, `secrets/`, `migrations/`, `.autopilot/`,
   `CLAUDE.md`, `AGENTS.md`). The park reason names the match and never repeats the secret.
2. Otherwise the master gets the task, the question with its options, and the project's context
   files, and returns an option or an answer, a topic, and whether the answer is easy to undo.
3. Code checks the answer. It parks the task when the master's topic is in `alwaysAsk`, when the
   answer is not reversible, when the master did not decide, or when the per-run limit is used up.
4. A usable answer is written into the task as `Answer: option N (pool master)` with a
   `Reason:` line, the task is triaged again and, if it is agent-ready now, implemented.
   When triage gave the question options, the master picks one option number from that list (a number
   outside the list is no answer, and the task is parked) and the choice is also written as a fact,
   `Decided (pool master): option N — <option text>`, so the second triage reads it as decided.
5. **Default instead of a park (Autopilot mode only, ADR 0036).** When the second triage still says
   needs-human and the question has a recommended option, the pool applies that default: it writes
   `Assumed (pool master): option N — <text>` into the task, stores a decision with `selfAnsweredForHuman`
   (listed under "Answered in Autopilot mode", with Undo) and does not park the task. It never does this
   with the mode off, for contracts, stored-data, rules, settings, secrets, paid or a `master.stayHuman`
   category, for a question about security or authentication (also when filed as `other`), or for a task
   whose write paths match a risk path; those park as before. Undo removes the assumption and parks the
   task again.

A failed run is first checked by code for infrastructure signs (signed out, usage limit, a program
that cannot start). The pool pauses with the reason and a retry time. Other failures go to the master:

- **infrastructure**: the pool pauses, same as above;
- **task**: one more attempt with the master's notes (the kept branch is renamed to
  `<branch>-attempt-N`), then the task is parked;
- **defect in Autopilot**: a `bug` task with a log excerpt is created, the task is parked, the pool goes on.

**The same unknown error in two tasks pauses the pool** (ADR 0209). A failure that no rule recognises still fails the
attempt and uses a retry. When the same first line of error text fails two different tasks within one hour, the pool
pauses and the Inbox "paused" item quotes the text. `error_max_turns`, `error_max_budget_usd` and
`error_max_structured_output_retries` (the task causes them) never count, nor does one task failing twice. The pause ends at
its retry time, by "Resume now" or by `autopilot pool resume`.

A pause blocks new runs until its retry time or until `autopilot pool resume`.

**A usage limit starts the pool again by itself.** When an unattended run ends because the subscription's usage
limit is reached, the pool installs a job `autopilot-<project>-resume` in the operating system's scheduler for the
first minute after the reset (D-062). It is apart from the schedule you set. The job runs `pool run --unattended
--resume-limit` (with what is left of `--limit`, and `--until`), and it removes itself once no usage limit pause is
left: you resumed, started the pool, or paused it. Nothing is scheduled for a lost sign-in or when the reset is
after `--until`. The job runs only while you are signed in to the computer; if it was off or asleep at that time,
the job tries again at the same time on the next day. Windows may not start it on battery power. If the job cannot
be installed, the run says so and you start the pool by hand. **Resume now** only lifts the pause; if no pool run
is working, start it with **Run pool**.

With `pool.startCommand` set, the job starts that script instead of `pool run` (ADR 0344; what is accepted is in
[UPDATE.md](UPDATE.md)). The script gets no arguments, so `--limit`, `--until` and `--release` of the stopped run are not
passed on. It must call `pool run --unattended`, or the next usage limit schedules nothing. A refused script, or one that
fails within three seconds, holds the pool paused with `Not started automatically: ...` on the Pool page. A script that
fails later, before its pool run, leaves the pause and the job, and the job tries again the next day. When the settings
cannot be read nothing starts, the job stays, and the reason is in the Inbox. Without the
setting the job runs the pool without the environment of the earlier run and says so.

**One slot stops them all** (ADR 0127). The pause is checked right before every Claude Code step, so once one slot meets the limit no other slot starts a step until the reset time. A shorter pause that comes later (an overload, a helper failure) never shortens it, and a run that failed with the limit does not count against the task's run budget.

**What you see while it lasts** (D-063). A step the limit ended reads "Paused: usage limit, resumes at 19:00" in
amber, not "failed", and uses no retry. The pause event and the report give the length ("until 19:00, 158
minutes"). Every page has a banner under the header with the account, the reset time, a countdown, **Resume now**
and **Add a sign-in** (a new login in its own config folder; the logins that exist stay as they are). It says a start is scheduled only when the job exists. A lost sign-in shows
the same banner without a countdown. The Pool page shows no banner: its state line says the same, with one
**Resume now** or one **Sign in**.

A person can pause the pool too, in two ways. **Pause now** (`autopilot pool pause --now`, or `POST /pool/pause`
with `{"now": true}`) stops the running agents within seconds: their edits are committed on the task branches, the
run ends, no retry is used, and the next run goes on from the saved work as after Ctrl+C (see the table under
"Restarting the pool or the site"). **Pause pool** (`autopilot pool pause`, or `POST /pool/pause`) finishes the
agent steps already started and starts no new task, also when the pause comes while the run is going. The status
shows Paused with the reason "Paused by a person" and the sub-status "finishing current tasks" while tasks
still run; once none runs, the sub-status goes away. A person pause has no retry time and never expires: only
`autopilot pool resume` (or the web resume) lifts it. Pausing twice changes nothing. Pause pool replaces a usage
limit pause (so nothing starts at the reset) and leaves a budget or other infrastructure pause with its retry
time; Pause now replaces any pause.

To stop one task and leave the rest of the pool running, the task panel's Stop calls `POST /pool/slots/{taskId}/stop`.
The run stops that slot's agent at its next turn (within seconds), its work stays on its branch, and the task is
parked as interrupted with the reason "Stopped by a person", so it waits in the Inbox for Retry or Put back; the
re-check never puts it back by itself. The answer is `{"stopped": false}` when the task does not run in a slot of a
live pool run.

A used-up budget is not a failure. When `maxAgentRuns` or the usage limit is reached, the pool stops,
the task that was about to run stays queued (no failure decision, no retry used, nothing parked), and
the Pool page shows "Budget used up, resets at ..." (the time the oldest counted run leaves the 24-hour
window). That message is only informational: the next run checks the budget again, so a raised limit
applies at once.

## The budget of one task

Retries and the re-check give a failing task new attempts, and without a total a task can loop put-back, failure,
put-back for days. So each task has a budget, counted in the workspace from `pool_agent_runs` for that task: at most
`budget.taskRuns` work runs (implement, retry and research; triage and master runs do not count) and at most
`budget.taskHours` hours of active time since its first work run. Time it is parked, queued for a slot, held by the
master's decision window, paused for the usage limit or waiting for another task's gate does not count (ADR 0090). The
task card shows the use in its meta line, for example "budget 3 of 8 runs, active 5 of 24 h (wall 96 h)".

In an unattended run a task whose budget is used up does not run again, and the re-check does not put it back (except a
task parked for its time alone whose active time is under the cap). Instead
the pool master chooses its final outcome once, from a closed list:

- **split**: 2 to 5 subtasks, each with a title and a text, are created under the task and added to the pool; the
  task is parked until a person closes it. A subtask of a split is never split again. The master names the files
  each subtask is expected to change; a subtask that shares a file with an earlier one (or that the master says
  needs it) gets `depends-on:<that subtask>` and runs after it, and the others run at the same time. The list only
  orders the subtasks, it does not limit what they may change.
- **rewrite**: a simpler title and text replace the task's; it goes back in the pool with a fresh budget.
- **close**: the task is closed as won't-do, with the reason as a comment.
- **person**: the task is parked for a person.

Code checks the answer (the number and size of subtasks, a changed and long enough text, a reason, the safety net)
and leaves the task to a person when it does not hold, or when the task source cannot do it (a tracker's tasks). The
work branch is cleaned up first, as for a run that died: commits that the base lacks are kept as
`<branch>-attempt-N`. When the master's decision window is full the task is parked as "budget pending" in the Pool
group, and the re-check asks the master when there is room. A task whose master already chose once goes to a person
without a new master run.

The outcome is a `budget-end` decision on the Inbox's answered list. **Undo** restores the task (its old text, or
reopened; the subtasks of a split are closed) and puts it back in the pool with a fresh budget (ADR 0046).

## A big task runs as vertical slices (slice plans)

A task that is too big for one implementer round is not split into new items, and size alone is never
a reason for needs-human. Triage answers `agent-ready` with a slice plan instead: the `slices` field of
its verdict, an ordered list of 2 to 6 slices, each with a `title` and a `description`, and
`reviewEachSlice` (default `false`). The plan is stored with the task's triage.

- **A slice is vertical.** It is a thin end-to-end change that builds, passes its tests and adds
  behaviour a test proves, for example "one endpoint with its UI and test". The first slice is the
  tracer bullet through every layer the task touches. A plan whose slice only names a layer ("Models",
  "Add the API layer", "UI", "All tests", "Database migrations") is refused as not vertical, and so is a
  plan of more than 6 slices. Triage then runs once more with the reason; a second refused plan fails
  the triage. An empty plan or a single slice means no plan.
- **One branch, one commit per slice.** The implement stage runs one implementer round per slice, in
  order, on the task's one branch. After each round it commits the slice and runs the project's build
  and test commands; the next slice starts only when both pass. A `dotnet test` run that fails on 10 tests
  or fewer runs those tests once more, alone, as the gate does; when they pass, the check passes and the run
  log names them as flaky (D-061). The check after a fix (the green-test step) does the same.
  The first line of a slice commit is made from the slice title in the project's commit style (`{subject}` of a
  `commitTemplate`); the task title is in the body.
- **One review, one gate, one merge.** The reviewer reads the whole change after the last slice, or
  after each slice when `reviewEachSlice` is `true`. Then the task gets exactly one gate and one merge. A slice is
  committed before its review. A review or fix that a stop or a usage limit interrupted is not lost: without an
  answer the reviewer reads the slice again, and its findings go to the next slice, which must fix them (D-065).
- **The pool checks the slice itself (task 628).** When an implementer reports a slice done, the pool runs the project's
  build and test commands. If one fails, the agent gets the failing output (the end of it) in a second round of the same
  slice; if the second round fails too, the slice fails as before. The extra round is an ordinary run of the role: it counts
  toward the role's limits and the retry limits, and there is no new setting.
- **A slice that is too big can be split (task 637).** The implementer may answer with `replan`: new slices (at least two)
  that replace the current slice and every later one. The pipeline checks the new plan like triage's (at most 6 slices in total,
  no bare layers), runs it, keeps what the round did in the worktree, and writes the re-plan into the history of the task. At
  most two re-plans per run; the plan is kept in the run folder (`slice-plan.json`), so the next attempt works the new plan.
- **A failed slice keeps the earlier ones.** When slice 3 fails (the run, its build or its tests), slices
  1 and 2 stay committed on the kept branch, and the retry (with `retry.continue`) starts at slice 3.
- **Shown while it runs.** The run log writes `implementer, slice 2 of 4: <title>` and the Pool page
  shows the same on the implementer chip of the task ("Implementer 2 (slice 2 of 4: <title>)").
- **Nothing in the tracker.** No item is created or closed in GitHub, Azure DevOps or any other tracker.

### Gate size limits: presets, task labels, precedence

The gate has two size limits, both for code outside tests: files (`gate.maxFilesChanged`, default 6) and added plus
removed lines (`gate.maxSourceLinesChanged`, default 150). Test lines have no limit. Each of the two comes from the
first of these that sets it:

1. **A label on the task** ("task label").
2. **The project's own value** in `autopilot.json` ("project setting"). It counts only when it differs from the
   preset's value (or, with no preset, from the default).
3. **The project's preset**, `gate.preset` ("preset normal").
4. **The built-in default** ("default").

**Presets.** The built-in presets are `small` (3 files, 80 source lines), `normal` (6, 150: the defaults) and `large`
(15, 600). A file may change them or add its own, and changing only `gate.preset` changes the limits:

```json
"gate": { "preset": "huge", "presets": { "huge": { "maxFilesChanged": 40, "maxSourceLinesChanged": 1500 } } }
```

An unknown preset name or a value of 0 or less is refused.

**Task labels.** `gate:files=40` and `gate:source=1500` set that limit for one task. Only labels count: text in the
task is never read, and the agent working a task cannot change its labels, so it cannot raise its own limit. A value
that is not a whole number greater than 0 is ignored with a warning in the run log and the gate result, and the next
source applies. A label limit is the whole limit: the slice multiplier below applies only to the other sources.

**Where to see and edit them.** The gate result and the task page show "40 of 40 files (preset normal)". The Settings
page (section Agent) and the setup wizard have a preset dropdown; the wizard writes only `gate.preset`. A number that
differs from the preset is saved as the project setting. The merge gate, the gate-limit hints, the triage size prompt
and the quality page all use these resolved limits.

### The size limit with slices

The gate's size limits (`gate.maxFilesChanged`, default 6, and `gate.maxSourceLinesChanged`, default
150; test files do not count) are for one task without a plan. A task with a plan of N slices may change
N times as much, so a planned task is not rejected for its size. The multiplier is capped by
`gate.maxSliceMultiplier`:

```json
"gate": { "maxFilesChanged": 6, "maxSourceLinesChanged": 150, "maxSliceMultiplier": 4 }
```

| Setting | Meaning |
| --- | --- |
| `gate.commandTimeoutMinutes` | How long one gate setup, build or test command may run on a clean checkout. Default 30, between 1 and 1440 (`ConfigLoader` refuses anything else). A command that runs out of it is an infrastructure stop: the task stays queued, no failure is counted, no test finding is made (a second stop on the same head leads to a normal attempt, which uses a run of the budget), and the pool pauses like for any network error. See `docs/GATE.md`. |
| `gate.maxSliceMultiplier` | The most a slice plan multiplies the two size limits by. Default 4. A task with N slices gets min(N, this) times the limits: with the defaults a 3-slice plan allows 18 files and 450 lines, and a 6-slice plan allows 24 files and 600 lines. A task without a plan keeps the plain limits, and a limit set by a task override (`files=`, `source=`) is never multiplied. `ConfigLoader` refuses a value below 1. Set it to 1 to keep the plain limits for planned tasks too. Triage refuses (in code) a slice plan with more slices than this (ADR 0136). |

When the gate refuses a planned task for its size, its finding names the slice count, for example
"(3 slices)".

## A failed gate gets a fix round, not a new attempt (task 641)

The gate was the slowest step and failed in 46% of its runs, and a failed gate threw the whole attempt away. Now a gate that
fails **only** because the reviewer asked for changes, or because the build or the tests failed on the clean checkout, does
not end the attempt:

1. The implementer gets one fix round on the same branch, with the reviewer's blocking findings, or the end of the failing
   output, or both. It is an implementer run recorded as the next round.
2. The reviewer reads what the round committed, also when only the build or the tests had failed
   ([ADR 0339](adr/0339-the-reviewer-reads-every-change-an-agent-makes-after-the-review.md)). Its new verdict replaces the
   earlier one, the higher shipping risk counts, and a second opinion that had run is asked again. The gate then collects its facts again, because the head moved, and
   decides as before.
3. After that one round the gate decides as it always did. Only a reviewer who asks for changes in a fix of the build or the tests
   starts one more round, within the cap of the run. A fix round that changes nothing does not run the gate again.

A change whose first gate passes is read once, as before. Conflicts with the base branch that an agent resolves in front of the gate are
read too, with the whole change; a merge git makes alone is not.

Size, paths, risk, deleted or skipped tests, a missing triage or a missing reviewer verdict still end the attempt at once.
The sub-step "Gate" (step Approve) of the task keeps one stored row for all of it; its outcome is `fixed-after-review` or `fixed-after-tests`
with the detail "1 round" (or `rejected-after-fix`), which is what the Pipeline page shows as "Gate: fixed after review,
1 round".

**Blocking and non-blocking findings.** The reviewer's answer has `findings` (blocking: wrong behaviour, a missing acceptance
criterion, a broken or weakened test, a security problem) and `notes` (everything else: style, naming, a possible clean-up).
Only a blocking finding makes `request-changes`. The notes go into the draft ("Reviewer notes (not blocking)") and never
block. What an approving reviewer lists as findings is read as notes.

A reviewer only reads: after each review, also one that failed or was stopped, the files it created in the worktree are deleted and the files it changed are restored, and the log names what was undone and what could not be (a commit the reviewer made is not undone). After a review cut off by a killed Autopilot process nothing is undone: the next run commits the files with the unfinished work, and names those the reviewer may have left in the log and in the commit message.

**Findings carry evidence (task 203, [ADR 0029](adr/0029-review-findings-need-evidence-and-code-drops-the-rest.md)).** A finding is an
object: `severity` (`blocker`, `major`, `minor`), `file`, `line`, `text`, `scenario` or `ruleId`, `fix`. An answer that does not match is
asked for once more; two bad answers are no verdict, and the gate rejects. Code drops a finding with no file and line, no fix, no scenario
or rule id, a style-only text (linters cover that) or speculative wording; merges repeats; and keeps at most 5 blocker or major findings
per round, with minors in one note. The model's verdict is never changed: a `request-changes` still rejects, and the dropped findings with
their reasons are shown in `REJECTED.md` ("Reviewer findings dropped by code") and the draft. The second opinion follows the same evidence rules.

**A new attempt starts from the last green commit.** The pipeline keeps the last commit of the task branch whose build and tests
passed (a finished slice, or a head the gate built and tested) in `green-commit.txt` of the run folder. A retry continues from
that commit, not from the broken head of the kept `-attempt-N` branch; the kept branch keeps the later commits.

## Limits protect, they do not stop work (task 637)

| Setting | Default | Meaning |
| --- | --- | --- |
| `roles.<role>.maxToolCalls` | 300 for the implementer and the red-test agent, 40 for triage, reviewer, research and spec | The **hard ceiling**: every call after it is denied, and the message says it is the ceiling. A value from an older config is read as the ceiling. |
| `roles.<role>.stallCalls` | 40 | The **stall check**: a role that can change files stops after this many tool calls in a row with no new file change and no new build or test run. The message says it is a stall. A role that only reads has no stall check (reading is its work), only the ceiling. |
| `roles.<role>.timeoutMinutes` | 60 for the implementer, 30 for the others | How long one run may take. Time the agent waits for a test slot does not count (ADR 0343). |

- **Always allowed.** The read-only git commands (`git log`, `git show`, `git diff`, `git status`, `git rev-parse`,
  `git ls-files`, and `git branch` to list only) are allowed for every role that has the shell. The project's own
  `commands.setup`, `commands.build` and `commands.test` are always allowed for the implementer, the red-test agent and the
  reviewer, whatever the language of the project.
- **A run that ran out of time is not a failure the first time.** The pipeline commits what is there as "not finished" and
  the pool starts the next attempt from it without using up a retry. A second time counts as a failure as usual.
- **The settings page** (Agent) shows the three values per role with their hints.

## Why a task waits, and for how long (task 1157)

When memory is over `pool.resources.maxMemoryPercent` the pool holds back every task but the first
("machine busy: memory is over 80%"). Three things explain such a wait:

- **Pool log.** When memory first holds a task back, `out/pool.log` of the project gets one line: the memory used,
  the limit and the five processes with the most memory, each with its name, pid, size and whether the pool started it
  (a descendant of the pool process). While memory stays over the limit no new line follows; one more is written the
  next time memory goes over again after it was under.
- **`pool status`.** A waiting task shows how long it has waited, for example `[waited 30 min]`.
- **Run folder.** Each wait of a task before it gets a slot is appended to `waits.jsonl` in its run folder:
  `reason` (`memory`, `cpu`, `usage-limit`, `serial-path`, `master-decision` or `other`), `detail` (the text shown in
  `pool status`), `started` and `ended`. A gap between a finished gate and the next round can be read from it.

Ending leftover agent or test processes is not part of this (see task 1064).

## A run that died

A running pool records a heartbeat every 30 seconds. If the process is killed, crashes or the machine
restarts, its slots and locks would stay forever. Instead, a run whose process is gone, or with no
heartbeat for 3 minutes and no live process, is dead. The next pool run, `autopilot pool status` and the Pool page release
what it owned: its project lock and task locks (even when the process id was reused), and its
running slots, which show as "interrupted" ("The run was interrupted ... The task is still in the pool;
the next run continues from the work saved so far"). Before a task starts, the pool also cleans up what
the dead run left for it: edits the agent had not committed are committed on the task branch, the
worktree is removed, an empty task branch is deleted, and a branch with commits is renamed to
`<branch>-attempt-N`, from which the run continues. The pool report lists both.

A run whose process still lives but whose heartbeat is older than 3 minutes is not dead ([ADR
0263](adr/0263-a-live-process-with-an-old-heartbeat-counts-as-alive.md)): it may be hung. `pool status` and the
Pool page say "the process is alive but its heartbeat is old", its slots and locks stay, and a second run is refused.
It is not recovered by itself: stop the process, then start the pool. A heartbeat write that fails is noted in
`out/pool.log` and tried again.

## An approved assertion hold goes back to the gate on the same head (task 1175)

A task the gate held for changed, removed or switched off (ADR 0340) assertions of existing tests (`ParkCode.AssertionChanges`, ADR 0203) keeps its
finished change and its approving review in the run's checkpoint. The pool parks it with that code whether it is
unattended or not, and counts it as parked, not rejected. When a person approves the held changes
(`autopilot pool approve-assertions`, the Inbox, ADR 0243) and the task text is unchanged and the task branch still
points at the approved head, the next pool run does not clean up leftovers, does not run the implementer or the
reviewer and reserves no run of the task's budget: it merges the base branch and runs the gate on that head, which
passes the approved changes. If the branch moved, the text changed, or the park had another code, the task is
implemented again as before. In a tracker project
the approval is given in Autopilot too: with `pool approve-assertions <tracker id>` or on the Inbox card.

## A task with the label security waits for a person's answer

A task with the label `security` gets no agent work (no implementer, no research) until its history holds a person's answer:
`autopilot task answer <id> --note "..."` or the Inbox. Until then it is needs-human, also when a stored verdict says
agent-ready (the label may have come later). A comment or a section "Answer from a person" alone is not an answer.
A task made from a labelled one (a split, a task under it, a research proposal, a follow-up, a defect or flaky-test task,
pull request feedback) has the label too and waits for its own answer. A waiting task is not put to the pool master at the
end of its budget; the master chooses after the answer, and the budget is not made fresh ([ADR 0312](adr/0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md)).

## A published change that waits for a person's review

Some changes pass the gate and are published, but are not merged into the integration branch: the task is parked with the code
`NeedsPersonReview`, no failure or retry is counted and the re-check does not put it back. The park reason starts with the pull
request link and says why:

- the change touches a path that always needs a person ([ADR 0258](adr/0258-a-change-to-a-needs-person-path-is-held-as-a-draft-not-rejected.md));
- the task is about security or authentication and a person answered or commented on it, or that could not be read
  ([ADR 0307](adr/0307-an-answered-security-task-is-agent-ready-and-its-pull-request-is-held-for-a-person.md)). The reason names
  the word or the path and where it was found; a word in the text of the task alone counts only for a high-risk task, for one
  rated without the rule of this hold, when a changed file is named after security, or when a source could not be read
  ([ADR 0345](adr/0345-the-security-hold-judges-a-change-by-its-subject-and-not-by-its-text.md));
- its added tests are Python and the test command is .NET, so nothing ran them
  ([ADR 0336](adr/0336-python-tests-in-a-dotnet-project-hold-the-change-for-a-person.md)).

The pull request is a draft when `publisher.draft` is on (the default).

## A published task whose pull request conflicts with main (ADR 0227)

The GitHub intake schedule run does the same look once per run, and when it puts a task back, the auto-start of ADR 0204
starts a pool run if none is alive. While a pool run is alive, every ten minutes it reads the pull requests with one `gh pr list` call (read only). A
published task (its last run passed the gate, and it is not queued, running or parked) whose open pull request GitHub
reports as `CONFLICTING` is put back in the pool and rebuilt on the current main. `MERGEABLE`, `UNKNOWN` or no state
leaves it alone. The put-back is stored with the main head it was made for (table `pool_conflict_requeues`), so a task
is queued once per main head. The Inbox shows one signal line (`pr-conflict`) naming the conflicting pull request while
the task waits; it goes when the task runs again or is done. The old pull request is neither closed nor commented on:
the only GitHub write is the usual publish of the rebuilt task's new pull request.

Before that, the pool tries to update the pull request's own branch: it merges the base into it and judges the result with
the full merge gate (ADR 0241, 0301). It switches auto-merge off before it pushes, and it stays off until the task is
published again. When the update is refused (a finding, no stored triage result), the task is rebuilt as above. A look
that cannot update (the intake run) queues the rebuild of a conflict that no update was started for.

- **Triage result.** The stored triage result is read first, before the agent or the gate runs. A missing one, or one made
  for an older text of the task (the text was edited after triage), refuses the update at once, so no paid run is made.
  The task is commented and rebuilt. An I/O or database error of this check refuses the update the same way.
- **One look at a time.** A look claims the task while it decides and works (a task lock, so the claim ends with its
  process). Another look, a second pool look or the intake run, leaves a claimed task alone.
- **Unfinished update (ADR 0310).** Before the update, the main head and a count are stored for the task
  (`conflict-updates/<number>.json` in the project folder of the workspace). The main head of the conflict is stored
  after the update ended (pushed, refused or fell back to a rebuild). Until then the next look that can update tries
  again. A look that cannot update leaves the task alone for two hours from the start of the unfinished update, then
  queues the rebuild, so a task is not stuck when no pool runs. When main moved meanwhile, it queues the rebuild at once.
- **Stop.** A pool that is stopped or cancelled during the update does not count it, so it is tried again any number of
  times. A missing claim of the task source (ADR 0261) is not counted either.
- **Error.** An update that ends with an error, or a process that was killed, counts. The task comment names the error.
  After two such tries on one main head the task is commented and rebuilt. A new main head starts the count again.
- **Cut-off run.** A test run that was cut off, or a gate that timed out, is tried once more, as in the ordinary gate
  (ADR 0052). A second one in the same update refuses it.
- **Warnings.** The warnings of the gate (a new package reference, flaky tests, a red base) are written to the pool log
  and to the task comment of the update. The warning that a changed test file is not named in the doubts is left out:
  an update has no implementer report.

## A published task whose pull request has a red CI is sent back (ADR 0251)

The same look reads the head commit and the checks of the open pull request. When a check finished red (`FAILURE`,
`TIMED_OUT`, `STARTUP_FAILURE`, `ERROR`; pending, skipped, cancelled and green ones do not count), the task is put back in the
pool with a comment that names the failed checks and the failing tests with their messages (read from the CI log), and a
`ci-failure` signal is written. The next agent run works in the pull request's own branch with that note, so the same pull
request is updated and no second one is opened. A head commit is sent back once (`ci-sent-back-head.txt` in the run folder),
so a red commit does not loop. Merging main into the branch (the conflict update above) is not a fix: a pull request that
conflicts only in generated files is merged and pushed, and its red CI still sends the task back.

## A queued published task whose pull request is merged is closed (task 1159)

A queued task that has a published pull request (its last run passed the gate and has a branch) is closed and taken out
of the pool when that pull request is merged, so no slot starts it again. The pool looks in two places. Right before a
queued task would start, it reads the pull request state through the pull request source. On every minute of the loop
it also looks at the queued tasks whose auto-merge decision is on, even when every slot is busy. A merge by GitHub
auto-merge is recorded as "Merged by auto-merge (#N)" in the task history; a merge by a person goes through the released
path with the merged pull request URL. No agent runs. An open pull request or a failed lookup leaves the task queued, and
it starts as before.

## Sending a task back with a note (ADR 0268)

To make a parked task do something different, tell the agent in a comment and put the task back: in the Inbox write the note and
press "Send back with a note", or run `autopilot pool unpark <id> --note "what is wrong and what to change"`, or first
`autopilot task comment <id> ...` and then `pool unpark <id>`. The next implementer run and every review get the comments
written on the task since its last implementer run in a section "A person sent this back" (oldest first, above the findings of
earlier reviews). They are binding: the reviewer says for each point whether it is done, and a point that is not done is a
blocking finding. Only comments of a person or the pool master count; comments of Autopilot itself and comments synced from a
tracker do not (they stay untrusted text, ADR 0123).

A finished draft that is sent back with such a comment is reworked even when its kept branch merges with main without a
conflict: the kept change stays, and the implementer and the reviewer run again and read the comments. Without a new comment, a
run that was really interrupted still goes on without a new implementer run, and a held assertion change a person approved goes
back to the gate on the same head.

## Started tasks go first (ADR 0075)

When a slot is free, the pool looks first at the queued tasks whose pipeline has started, in their pool-list
order, then at the rest, in their pool-list order. A task has started when the workspace database holds an
`implement`, `retry` or `research` agent run for it, or its slot is "interrupted" (see above). Dependencies,
`overlap` and `serialPaths`, parked tasks and pauses work as before: a started task that waits for another task
still waits, and the next task takes the slot. `autopilot pool list` and the Pool page show the queue in this
order and mark the started tasks; the number `pool list` prints is the place in the pool list that
`autopilot pool move` changes.

## The label `urgent` puts a task first (ADR 0271)

A task with the label `urgent` goes to the front of the waiting tasks when it enters the pool (`pool add`, the intake, an answer
that puts it back), behind the urgent tasks already at the front, so two urgent tasks keep the order they came in. When the label is
added to a task that already waits (`autopilot task label <id> urgent`, the site, or an intake sync), the task moves there once;
removing the label moves nothing back. Running tasks are not stopped, started tasks still run first (ADR 0075) and `depends-on`
still holds: an urgent task waits for its dependency like any other. A person can move it with `autopilot pool move`, and the pool
does not move it again.

The GitHub intake copies `urgent` only from an issue opened by the GitHub Actions bot account (the issue that `release.yml` opens
for a red daily run has `bug`, `tests-red` and `urgent`). For every other author it is dropped; set it yourself with `task label`.
`pool list`, `pool status` and the Pool page show an urgent task with the word "urgent".

## Restarting the pool or the site

Where a restarted task continues is stored in its run (ADR 0202, the run model in `Runs/`): the next pick of a stopped run
continues it at its stored step when its checkpoint was made for the task's present text, and any other end starts a new run.
The checkpoint and the branch are the saved work; the run says which step comes next. Task labels never say where a run is.

**The pool.** `autopilot pool pause --now` ends a run within seconds and keeps the saved work (see the table
below). The way that also repeats no step is to pause, wait and restart:

```
autopilot pool pause     # no new task starts; the started ones finish, then the process ends
autopilot pool resume    # after the restart: a pause by a person does not expire
autopilot pool run
```

Waiting can take as long as the longest running task. A pool that is stopped at once (Ctrl+C, a closed
window, a killed process, a reboot) goes on with its work too (D-059):

| Stopped during | Kept | Done again |
| --- | --- | --- |
| triage | a finished triage | an unfinished one |
| implementer | the edits (as a commit) and the agent's conversation | the rest of the work, in the resumed conversation |
| a slice of a plan | the finished slices, and the edits and conversation of the current one | the rest of the current slice |
| the red-test step | nothing | the whole attempt, on a clean start |
| a review fix or a conflict run | the commits and edits | an implementer run over the saved code, in a new conversation |
| the review or fix of one slice | the slice, the edits and what the reviewer asked for | the review (if it had not answered), else the next slice fixes the findings too |
| review | the implementer's change | the review |
| gate | the change and the review | the gate (no agent) |
| merge | the change and the review; a merge that landed counts | if it did not land: the gate, publish and the merge (no agent) |

Ctrl+C commits the edits before the process ends. After a kill or a reboot the next run does it. A run
starts over when the task text changed (a small edit after a passed gate, which triage finds to have the same
scope, gets a delta attempt instead: ADR 0056), when a conflict between the base and the kept branch stays unresolved, or
with `retry.continue: false`. A repeated agent run counts against `budget.maxAgentRuns`. A restart uses no
retry. If only the pool process was killed, check that none of its `claude` processes still runs before
you start the pool again.

**Self-update (off by default).** Fixes merged to `main` take effect without a person when `pool.selfUpdate` is on
(`autopilot pool self-update --on`; `--off` turns it off). Run `autopilot pool self-update` from an OS schedule or a
terminal, from the app folder of the running build (not from the UI, which the update stops); `--check` only says whether
an update would run. One update does this (ADR 0067, D-120):

1. Fetch `origin/main`. Nothing happens when it is the running build or a commit that failed before.
2. The commit's CI must be green (`gh`); when CI is unknown, a local build and `dotnet test --filter "Category!=E2E"`
   must pass.
3. Publish it into `app-<sha>` next to the running build. The running folder is never touched, and an existing folder
   is never published over.

The source is the same as for `autopilot update` (ADR 0196): the newest release on NuGet.org by default, and the
steps above only for a clone build (its version has a `-main.` part) or when a clone was chosen (`autopilot update
--clone`). From the feed, step 1 asks NuGet.org for the newest stable release and does nothing unless it is newer
than the running version; step 2 is skipped (the release workflow tested it); step 3 is
`dotnet tool install Autopilot --tool-path app-<version> --version <version>`. A release's database migrations are
not known beforehand, so it is treated as one with a migration: when it is not healthy there is no rollback (steps 4
to 6 are the same).
4. Pause the pools and wait for the running tasks; after 90 minutes "pause now" saves their work (D-059). Stop the UI.
   Old and new build never run at the same time.
5. Start pool and UI from the new folder (a cmd script through WMI, outside the app container, logging to
   `<workspace>/self-update`). Within five minutes the new pool must beat and the UI answer.
6. Healthy: re-install the OS job of every enabled prompt schedule for the new exe, lift the pause the update made, write
   a `SelfUpdate` pool event. Not healthy: stop the new processes and start the old build again; one Inbox item says it
   was rolled back and the commit is not tried again. If the new commit has a database migration the old build cannot open
   the database, so there is no rollback: the pool stays stopped and paused and one Inbox item tells a person.

Only one update runs at a time. State, log and the alert are files in `<workspace>/self-update` (`state.json`,
`self-update.log`, `alert.txt`). After you looked at the Inbox item, run `autopilot pool self-update --clear`.

**The site.** `autopilot ui restart` stops the UI only: a pool or a job started from the UI keeps
working. As a systemd unit (`autopilot ui install` on Linux) it is restarted by systemd with `KillMode=process`, so only the
UI process ends and a pool or job started from the UI keeps working (tried with throwaway units and `systemctl --user
stop`: a child started with `setsid` was gone with the default `KillMode=control-group` and stayed alive with
`KillMode=process`). If the unit was installed before this setting, run `autopilot ui install` again; doctor warns
about it (it reads the unit file and the `.conf` files of `autopilot-ui.service.d`). **Update** is different:
on Windows its helper script kills the UI with every process it started,
including a pool started with **Run pool**. Pause the pool and wait before an update; if you do not, the
tasks continue as after any kill.

Every decision is stored (task, question, answer, reason, topic, time). `autopilot pool decisions`
lists them; `pool decisions revert <id>` (or the button in the UI) takes the answer out of the task,
puts the task back in the pool (an answer given for you parks it for your answer) and counts the undo. That count
will feed the trust levels.
Parked tasks: `autopilot pool parked`, `pool unpark <id>`.
Closing a task by any path (`task close`, `task close-merged`, the Web close, a task that closes its parent, an
imported closed state) takes it off the parked list and out of the queue in the same step, and the task history says
so; a running task is stopped at its next step. The copy of a tracker item leaves both lists under its tracker id and its own
number, unless that number is the tracker id of another item. An item that only left the tracker's query keeps its records, because it can still be open there.
`task reopen` does not put a task back in either. A pool run also drops parked and queue
records of closed or missing tasks when it reads its state, which cleans up what was written before this rule.

**A stored needs-human triage waits for a person (ADR 0212).** A moved base or integration branch alone does not
make it stale and does not start another triage. The pool triages the task again only when its text or its labels
changed, or when a person asks; each such triage writes a `Retriage` pool event that says why.

**An answer that does not unblock the task.** After the master answers, the task is triaged again. If triage
still says needs-human, the task is parked. That happens when the next step can only be taken by a person (a
decision a person already made, a count only a person can run). Each such answer counts. After two of them
the master does not answer the task a third time: the park says so, and the re-check does not put the task
back. A person who puts it back (an answer in the Inbox, `pool unpark`, an ending) resets the count. The
Inbox row and `pool parked` show how often the master answered, its last answer, why the task is still
there and what a person must do (`master` in `pool parked --json`).

**Parked tasks in Autopilot mode.** The pool looks at them again after a park, after a merge and at each
self-check (D-067). A task comes back when a task it waited for has merged, and once after an infrastructure
error. When its retries are used up:

- if it needs a file the agents cannot write or delete, the park reason names it. Allow it in
  `.autopilot/autopilot.json` or make the change yourself. Once it is allowed, the task gets one attempt;
- else the master reads why it failed. The task gets one attempt when the base has a newer fix of the failed
  tests, when they are unstable, or when the master has concrete notes, and code agrees. Otherwise the reason
  starts with "Stays for you:". There is one such attempt per task until you put it back.

A task that triage calls already done is checked: for each acceptance criterion a file, a line and a test that
passes. The Inbox shows the result with **Close task** and **Not done, build it**; the pool never closes a task.
Undo of a put-back parks the task again as it stood, and the pool leaves it until you put it back. Pause the pool
first when the task is running.

Questions are answered only for tasks kept in the workspace. For a project whose tasks live in a
tracker the master cannot write the answer, so those tasks are parked.

`POOL-REPORT.md` lists what was done, rejected, parked, decided by the master, found as bugs, not
reached, and how many agent runs were used.

## Several agents at once

`concurrency` is read again before each task starts, so a change on the Pool page or from
`autopilot pool settings --concurrency 3` applies to the next task of a running pool; agents that
are working finish first. The other `pool` settings are read again before each task too. Every other
setting is read once, when the run starts: a change to `gate` (for example `gate.testPaths`) applies
from the next pool run, so a task rejected for a rule you just changed is rejected again in the same
run. When `autopilot.json` was written after the run started, `autopilot pool status` prints a note
and the Pool page shows it; `GET /api/projects/{key}/pool/status` has `settingsChangedAfterStart`. Rules:

- each agent has its own worktree and branch, and each task its own lock (a row in the workspace
  database; a lock whose process is gone is taken over);
- `overlap` decides when tasks wait for each other because of their paths. `off` (the default):
  nothing waits. Before its gate each task merges the current head of the integration branch into its
  own branch, and when that conflicts one implementer run resolves the conflicts in place, so the gate
  checks the files that will be merged. `serial-list`: tasks wait only when both name the same hot
  file of `serialPaths` (a concrete path, or the folder that holds the file at its own depth; a broad
  glob such as `src/**` and any path under `tests/` never counts), for files that clash without a text
  conflict, such as numbered migrations. `strict`: the rule in the next item. A conflict that is still
  there at the merge into the integration branch (the implementer could not resolve it, or the branch
  moved again) is not written into the task text: the task gets a delta attempt on top of the head that
  passed the gate (ADR 0056). That attempt merges the integration branch, an implementer run resolves
  only the conflicting files, the reviewer reads only the part since the gated head (the whole change
  when that part touches a risk path or a protected path), and the gate runs again. No triage runs.
  The first conflict uses no retry; a second one uses one of the `onFailure` retries, and after the
  last one the task is parked;
- in `strict` mode, two tasks that may write the same files do not run together. A task's write paths are the globs in
  a `Paths:` line of its text (`Paths: src/Billing/**, tests/Billing.Tests/**`; a note in parentheses is read as
  globs, so `src/X (a.cs, b.cs)` means `src/X/a.cs, src/X/b.cs` and `src/X (settings page)` means `src/X/**`), else the expected
  write paths triage stored for it (`writePaths`, a structured field), else the project's
  `writablePaths`, which overlaps almost everything and so serializes the task. A task that is not
  triaged yet falls back to the project's paths until its triage finishes, then the pool looks again.
  Two globs overlap when the literal folder prefix of one contains the other's (a pattern without a
  wildcard names one file and overlaps only a pattern that matches it). Triage can guess wrong: the
  implementer may still write inside the project's writable paths, and two such tasks then meet at the
  integration branch, where a merge conflict or a red build parks the later one. `strict` is an analyzer (ADR 0237):
  a task also waits for an overlapping task that is published but not merged yet, and starts when it has merged; the
  reason names the file ("shares files with task 1 (both change src/X/PoolTasks.cs)"). Free tasks start in this order:
  started ones, tasks others depend on, smaller tasks, queue order. The pool recomputes the plan on every pass (after each
  merge and triage) and the Pool page shows the planned order, the waves of parallel tasks and each wait reason
  (`plan` in the status API). The default stays `off`;
- a label `depends-on:<id>` holds a task back until that task has merged: a task that is queued, running or parked
  (in this run or an earlier one) holds it back. While Autopilot mode may still put a parked dependency back, the
  dependent waits in the queue. Once the dependency is left for a person (rejected, needs-human, or a park the
  re-check will not put back), the dependent and its own dependents are parked with the code `DependencyParked`
  and that root task; they come back when the root merges, without the master and outside the daily cap of
  put-backs (ADR 0044). A closed dependency counts as done, like a merged one, even if an old parked or queue
  record of it is still there; the pool and the re-check of parked tasks both read it so;
- all agents share one budget, and an infrastructure failure stops the whole pool;
- the Pool page shows who works on what, and why a task waits ("all 2 slots are busy",
  "shares files with task 4 (both change src/Pool/**)", "waits for task 3 (depends-on)").

A dependency in meaning, where one task uses an API, a type or a setting that another adds while their paths do not overlap, can be
proposed instead of written by hand (ADR 0096). The "Run pool for this group" summary has a **Propose links** button. It starts one
read-only planner run (the `link-planner` role of the prompt library: no worktree, no writes) over the open tasks of the group:
id, title, text, `Paths:` lines, the write paths of triage and the `depends-on` labels they have. The planner answers
`{task, dependsOn, reason}`; code leaves out links that are there already, links outside the group, a task that waits for itself,
and refuses, with the reason shown, a link that would close a dependency circle (also through links proposed earlier in the same
answer). The dialog lists each proposal as a checkbox with its reason: Confirm adds the checked ones as `depends-on:N` labels, then
starts the run; Cancel adds nothing. In Autopilot mode no dialog is shown: the group run asks the planner first
(`pool run --link-tasks`, started by the page), the master adds the links itself, and each is a master decision of kind
`depends-on` in the Inbox with Undo, which removes that label. The planner is for local tasks only: a tracker item's labels are not written here.

A `depends-on:N` label is honoured for tracker tasks too (ADR 0166). A person puts it on the local copy of the tracker item
(`autopilot task label`), with N the tracker id the pool uses; the pool reads it from the copy found by the item's external id and waits,
parks with `DependencyParked` and comes back as for a local task. A tracker sync keeps the `depends-on:` labels of a copy; its other
labels follow the tracker and the next import removes them, so any other label is added as a tag in the tracker. `autopilot task label` on a tracker copy says so, says that N in `depends-on:N` is the tracker id (the work item id), not the Autopilot task number, and warns when no imported task has that tracker id. When triage asks whether a tracker item should wait for another, its question names the exact tag, for example "add the tag `depends-on:15360` to the work item". The tracker's own dependency links (Predecessor, "blocked by") are not read.

Which number counts in `depends-on:N` is decided in one place (`DependencyIds.Resolve`), used by `task label`, triage and the pool: for local tasks N is the Autopilot task number, and this holds for tasks imported from GitHub too (write the task number, not the GitHub issue number); for the copy of a tracker item N is the tracker id. `autopilot task label` on an imported task warns when the pool cannot resolve N ("no task N" or "no imported task has the tracker id N"), and when N is another number of an existing task (for example the GitHub issue number) the warning names the label to write instead, such as `depends-on:1294`. The tracker-id note is printed only for a tracker project.

Triage and investigate read the branch the task will be built on, fetched fresh: the branch of its release (the `release:<name>` label, else the iteration), else the base branch (the integration branch while one is in use). `autopilot run` builds every task on the base branch, so it reads that one. The stored result names the branch and commit read (`readBranch`, `readCommit`).

Triage treats a declared `depends-on` label as authoritative. Its input lists each declared dependency and whether it is already merged into the base branch. When the only open problem is a dependency that has not merged yet, triage asks no question and does not answer `needs-human`: it judges the task as if the dependency were merged, uses that task's text as the contract, and notes in the reason that the task waits. A dependency that is not declared with a label still becomes a question.

## The integration branch (on by default)

With `integration.enabled` (the default) the pool does not send each task to the base branch:

1. The first pool run creates `integration/<date>` (or `integration.branch`; `{date}` becomes
   `yyyyMMdd`) from the base branch and remembers it.
   A run started from a task group ("Run pool for this group", then Confirm) names a branch it creates
   `integration/<date>-group-<id>` (the usual name plus `-group-<id>`); the summary shows the same name.
   If the project already has a stored integration branch, the group run uses it and the summary shows it.
   A whole-pool run keeps the usual name.
   After `autopilot pool integration new` the next run always starts a fresh branch from the current base branch:
   when the name is already taken by a branch, local or on the remote (for example the one of earlier today), it
   gets the first free suffix, `integration/<date>-2`, `-3`, and so on. A run that continues the stored branch
   keeps its name. The same holds for a fixed `integration.branch` and for a release branch.
2. Task branches start from the integration branch, so a task can build on the one before it.
3. After a task passes the gate and the review, the pool merges it into the integration branch with
   a merge commit in a temporary worktree, then runs the project's build and test commands. If the
   merge conflicts or build or tests fail, the merge is undone, the task is parked and the reason is
   shown. `integration.verify` sets how often that check runs: `changed` (default) skips it when the
   merge result is exactly the tree the task's own gate already built and tested in full (the
   integration branch had not moved since the task started, and `gate.scope` is `full`); `always`
   checks after every merge. The check runs inside the merge lock, one merge at a time, so skipping it
   frees the other agents sooner.
4. When you are ready, `autopilot pool integration pr` (or the button on the Pool page) pushes the
   integration branch and opens one **draft** PR into the base branch with the `gh` program (a normal PR when the
   project's top-level `publisher.draft` is `false`, default `true`; ADR 0157). You
   run `autopilot pool integration review` (records and prints the head commit you
   review) and then `autopilot pool integration merge`, which checks the head is still that commit
   (it refuses when the branch changed since), marks a draft ready with `gh pr ready` and merges only at that commit
   (if `gh pr ready` fails, run it yourself and merge again) (see [GATE.md](GATE.md)).

The pool refuses to use the base branch, `main` or `master` as the integration branch, and it never
marks a PR ready or merges one on its own; the final merge is always triggered by a person. `autopilot pool integration new` starts a new branch at the next run. A pool that is running when it is used does not need to be started again: at its next merge it creates the new branch from the base branch, as `pool run` does (ADR 0291), tasks it starts after that are cut from the new branch, and tasks already running catch up from and merge into it. The switch, with the carried and put-back tasks, is written as an `IntegrationSwitch` event of the run. The new run or the switch carries every task merged into an earlier integration branch that never reached the base branch into the new one (a task whose carry fails goes back to the pool with a note, ADR 0048).
To send each task PR straight to the base branch instead, set `pool.integration.enabled` to
`false` in the pool settings.

### Review comments and red checks on the final PR (ADR 0200, off by default)

After the final PR is open, `autopilot pool integration feedback` reads it once with `gh` and turns what needs work into
Inbox tasks, so nobody copies a comment back by hand. It supersedes D-074 for this one case; the pull request watcher
(`PrWatcher`) still only reports. Settings, in `autopilot.json` (all in [SETTINGS.md](SETTINGS.md)):

| Key | Default | Meaning |
| --- | --- | --- |
| `pullRequests.feedback.enabled` | `false` | The kill switch. While `false` nothing is read from GitHub and nothing is written. |
| `pullRequests.feedback.allowedAuthors` | `[]` | GitHub logins whose review comments may become tasks. Kept by you; empty means no comment is acted on. |
| `pullRequests.feedback.maxRounds` | `3` | Rounds (tasks) per pull request, 1 to 10. When it is reached nothing more is created and the log says so. |

What it does, in order:

- A comment from an author on the allow list that only approves or thanks ("LGTM", "thanks!") creates nothing. A question
  creates an Inbox task labelled `pr-question`; any other comment creates a task labelled `pr-fix`. Comments of anyone else
  are ignored and logged by author, never by text. Comments written by Autopilot itself (they end with its marker line) are skipped.
- A failed check run creates one task labelled `pr-ci` for each head commit, naming the failing checks and steps and holding
  the tail of the failed log (`gh run view --log-failed`, at most 3 runs). Checks are read from the pull request, never from
  comment text, so a red check needs no allow list.
- The comment text and the log are untrusted: they are cleaned like an issue text and quoted line by line, and the task text
  says they are data, not instructions. Title and labels are written by Autopilot.
- The tasks are ordinary Inbox tasks. They are triaged, built on their own branch, pass the gate and the review, and the pool
  merges them into the integration branch like any task. The command queues nothing itself.
- It replies in the comment's thread (a fixed sentence with the task number, never the comment text). That is the only write
  to GitHub: it never merges, approves, marks ready, resolves a conversation or changes branch protection, and its gateway has no
  operation for them.
- Each task has a history line `Round N of M on owner/repo#N: <what triggered it>`; the command prints the same lines.
  The round count is the number of tasks made for the pull request (`github-pr:owner/repo#N:` external ids), so a second
  run creates nothing twice.

It needs `gh` 2.48 or later, signed in, and a GitHub final PR. Run it by hand, or from a schedule of your own;
there is no built-in schedule yet. A reply that the fix landed is not built: the reply says the task was filed.

### The release of a run (task 804, ADR 0102)

A project that defines `releases` can start a run for one release: `autopilot pool run --release <name|none>`.

- The release is fixed when the run starts and is never read again. The run takes only queued tasks of that release
  (by their `release:<name>` label or tracker iteration); `none` takes only tasks without a release. Other queued tasks
  stay in the pool for their own run.
- Without `--release`, a project with releases uses the current release (`none` when no release is current). The output
  says so. A project with no releases takes every queued task, as before.
- The run records its release on its start event: `autopilot pool status` and the Pool page name it.
- The Run dialog of the Pool page sends the release selected in the header; under "All releases" it asks for a release
  or "No release", with the current release chosen first.
- A release run has its own integration branch, `integration/<date>-release-<name>`, cut from the release's branch.
  Task branches start from it, so they build on the release branch, and its final pull request targets the release
  branch. It is stored in the table `pool_integration_release`; the project's own integration branch is not touched.
- A task that depends on a queued task of another release waits in the pool: that dependency is merged only by the run
  of its own release.
- With `pool.integration.enabled` false there is no integration branch: task branches of a release run start from the
  release branch, and each task pull request targets it.
- The `none` run keeps the project's integration branch and base branch unchanged. A project with no releases is
  unchanged too.
- A release branch is not given the tasks carried from an earlier integration branch (ADR 0048), and what was merged
  into a release branch is never carried into the project's branch.
- The final pull request of a release: `autopilot pool integration --release <name>` and its `pr`, `review`, `merge`
  and `new` subcommands work on that release's branch. Without `--release` they work on the project's branch;
  `autopilot pool integration` also lists the release branches. The Pool page has a final PR button for each.
- A run of a task group from the Tasks page uses the release the same way; a named release uses its own branch, not a
  group branch.
## Related projects (ADR 0099)

A project can name other projects of the same workspace whose repositories its triage and implementer runs may read, for
example a front end that calls a backend:

```json
{ "related": [ { "project": "backend", "why": "the API contracts the client calls" } ] }
```

- `project` is the key of another project of the workspace. The config check refuses an unknown key, the project itself, a
  duplicate and an empty key.
- Before a triage or implementer run Autopilot fetches the base branch of each related project and moves a read-only copy to its
  head: a detached worktree in `<workspace>/projects/<this project>/related/<key>`. Your own working copy is never used. A
  project that cannot be prepared is skipped and the run log says why.
- The prompt gets a "Related repositories" section: key, why, folder, and "read-only, read its AGENTS.md or CLAUDE.md first".
  A project without `related` gets no section.
- The folders are read-only folders of the tool policy: Read, Grep and Glob work there; Write, Edit and Bash on those paths are
  denied. Reviewer and research runs do not get them.
- Triage may ask `needs-human` with "needs a change in <project>" and offer an option with the action `close-and-follow-up`
  and that project in `optionProjects`. Saving that option closes the task and creates the option's text as a task of the
  related project, with a line naming the original task. A project that is not in `related` is ignored: the follow-up stays a
  person task. The two tasks are not linked with `depends-on`.

## Scheduled runs

```
autopilot schedule set --at "2026-11-28 02:00" [--repeat none|daily|weekdays|mon,wed,fri]
                       [--until 06:00] [--limit 8] [--unattended] --yes
```

Without `--yes` only the plan is printed. `--at HH:mm` alone still means every day. With a date and
no `--repeat` the run happens once. The job is installed in Windows Task Scheduler or the user's
crontab, as the current user, and starts `pool run` with `--limit`, `--unattended` (when asked, or
when the pool is unattended), `--until` and a hidden `--scheduled`. `--until` stops the pool from
starting new tasks after that time of day. Times are local; the UI shows the time zone.

A one-time job is installed as a daily one that the command's `--only-on <date>` guard lets run on
that date only, and it removes itself afterwards (the date format of `schtasks /SD` depends on the
computer's region). A run missed because the computer was off is started by a second job that runs at
sign-in (`autopilot schedule catch-up`), if the stop time of that run has not passed (without
`--until`, within 12 hours of its start). On Windows the sign-in job is installed for the current user
without elevation (a task XML with a logon trigger limited to you, `schtasks /Create /XML`). If Task
Scheduler still refuses it, the note names the `schtasks /Create ... /SC ONLOGON` command to run from an
elevated prompt, and you can run `schedule catch-up` by hand.

The Pool page has the same: date, time, repeat, stop time, limit, a confirmation that describes
what will happen, the next run, and a button to cancel.

### Prompt schedules: `allowedCommands`

A prompt schedule (`autopilot schedule add`, the Automations page) may have its own `allowedCommands`: shell command
prefixes, the same format as `roles.*.allowedCommands`, that only its run may use on top of `git status`, `git diff`,
`git log`, the implementer's list and the fixed `autopilot` commands. Set them with a repeatable
`--allow-command "mytool query"` on `schedule add`, or in the schedule editor; `schedule show <id>` prints them. A line
with a shell operator, or an `autopilot` command, is refused when saved, and the message names the line. A schedule
without the key behaves as before. See ADR 0171.

## The knowledge keeper after a run

When a pool run merged something, the knowledge keeper reads the merged tasks and stores proposals (new entry,
change as a diff, possibly stale, and an ADR when a default, a rule or a rejected option is not in the code). A
second run happens once a day by the project schedule (`kb keeper --trigger daily`). It is skipped when nothing was
merged since its last run, and it stops, with the reason recorded, when the pool's agent run budget is used up. It
shares that budget with the pool.

The end of a pool run prints how many proposals wait ("N knowledge proposal(s) wait for a person"), and the
Proposals button on the Knowledge page shows the same count. Nothing is written to `docs/knowledge` or `docs/adr`
until a person accepts a proposal.

## Running the pool from an app container

On Windows, a process started from a packaged (MSIX) app, such as the Claude desktop app, runs in an
app container: it sees `%LOCALAPPDATA%` redirected to `...\Packages\<name>\LocalCache\Local`. The pool
puts its worktrees under `%LOCALAPPDATA%`, but its child processes (build, tests, git) can run outside
the redirection and look in the real folder. The build then fails with "Could not find a part of the
path", and the check after a merge into the integration branch undoes the merge.

Autopilot detects this: `%LOCALAPPDATA%` contains both `\Packages\` and `\LocalCache\Local`, or the
process has a package identity. Then:

- `autopilot doctor` prints a WARN line named `app container` with a fix (a warning does not fail doctor);
- `autopilot pool run` prints the same warning, and it is the first entry of the run's timeline;
- the Pool page status shows "started inside an app container: builds may fail".

The fix is to start the pool outside the app:

- from a normal terminal (Windows Terminal, PowerShell or cmd opened from the Start menu):
  `autopilot pool run`;
- or as a scheduled task: `autopilot schedule set --at HH:mm --yes` (see "Scheduled runs"), which Task
  Scheduler starts as the current user, outside any app container.

The worktree root does not change in this version.

## Command line

```
autopilot pool run [--limit N] [--unattended] [--until HH:mm]
autopilot pool settings [--unattended true|false] [--concurrency N] [--master true|false]
                        [--max-agent-runs N] [--stop-at-usage N] [--integration true|false]
autopilot pool status | pause | resume | decisions [revert <id>] | parked | unpark <id>
autopilot pool integration [pr | new | feedback]
autopilot schedule set | show | remove | catch-up
```

## A merge waits for green CI (`gate.scope: ci`, ADR 0236)

With `gate.scope: ci` the gate runs a narrow test set (docs/GATE.md) and the full suite is the pull request's CI. The pool merges
a task into the integration branch only when the CI checks of its pull request (read with `gh pr view <branch> --json
statusCheckRollup`) are all green. Red, still running or missing checks keep the task unmerged: it is parked with the code
`MergeWaiting` and the reason ("CI is red: ...", "CI is still running: ...", "the pull request has no CI checks"), no failure and
no run of its budget is used, and the re-check puts it back later (same path as a busy integration branch, ADR 0051). With any
other scope no CI status is read and the merge is unchanged. The final pull request to the base branch is merged by a person.

## Drafts the local publisher made (ADR 0229)

With `modules.publisher.type` `local` (the default) a finished task is a local branch `autopilot/<id>` that is not pushed; the Pool page and
the task timeline say "local branch autopilot/<id>, not pushed", and "PRs go to <base>" is shown only when the publisher pushes. `doctor`
and Settings warn when the GitHub intake is on, the remote is GitHub and the publisher is `local`.

After you choose the `github` publisher, `autopilot publish <id>` pushes the branch of a task with a passed gate and opens one pull request
(title cut at a word, at most 72 characters; `Closes #N` for a task from a GitHub issue). A second call changes nothing. It refuses with the
local publisher, without a passed gate or local draft, and for a task already merged into the integration branch. The Pool page button
"Publish waiting drafts" (`POST /pool/publish-drafts`) does it for every waiting draft; Settings offers the same click after the publisher
changes from `local`. Nothing is pushed without the command or the click.

## Limits of this version

- The usage stop is not active. The usage readings of the Claude sign-ins (see "Choosing the sign-in by usage")
  only choose the sign-in; `stopAtUsagePercent` stops nothing, and no stop is switched on for an existing project
  (ADR 0331). The setting is kept and validated (1 to 100), and `autopilot doctor` warns when it is set. At the
  subscription limit the pool still pauses until the reset. `budget.maxAgentRuns` always applies.
- **Choosing the sign-in by usage (ADR 0331).** With two or more sign-ins the pool loop reads `claude -p "/usage"` in
  each config folder, at most once per 5 minutes for the whole workspace (pools in other processes share the check
  through `claude_sign_in_usage`), in the background and never in the path of a run. A new run goes to a sign-in with
  more of its week left, in proportion: 90 % and 7 % of the week used give about nine runs in ten to the second. A
  sign-in at or above the workspace setting `claude.usageLimitPercent` (default 95, 5-hour or weekly) gets no new run
  while another has room, until its reset time. A resumed run stays on its sign-in. With no reading, an old one
  (older than 15 minutes by `cachedUsageUtilization.fetchedAtMs` of the folder's `.claude.json`: Claude Code may answer from
  its cache), text that cannot be read or a time-out, the sign-ins take turns as before and the pool log says so once.
  When all sign-ins are above the limit the turns go on until Claude Code reports the real limit. The Pool page row
  "Claude sign-ins" and Settings show both usages with the reset times and why a sign-in gets no new runs; an old
  reading is never shown. With one sign-in nothing is read.
- **A sign-in whose plan ended (ADR 0349).** When a run ends with Claude Code's answer that it can't use the subscription (the plan
  ended or a payment is past due), that sign-in is skipped and the run starts again at once on another one. It is no failure of the task and
  uses no retry. The sign-in is tried again after 30 minutes, when the pool is resumed, or with **Check** in Settings, so it comes back after
  the payment. The Inbox, the sign-in line, `autopilot pool status` and `autopilot doctor` name it until it works. The pool pauses only
  when no sign-in can be used; the pause says why, and an unattended pool starts again by itself for the next try.
- **API-key runner (ADR 0195).** `runner` (project) and `roles.<role>.runner` choose `subscription` (default), `api`,
  `bedrock` or `vertex`. With `api` the key is read from the environment variable named by `apiKeyVariable` (default
  `ANTHROPIC_API_KEY`) and goes to the `claude` process of that run only; gate, build and test commands never get
  `ANTHROPIC_*`. Bedrock and Vertex use their usual environment settings. Without the key variable, `autopilot doctor`
  fails and runs on that runner do not start. A run's cost is the one it reports. **Not built yet (follow-up):** the pool
  budget in money, and the optional fallback that continues on the API runner when the subscription limit is hit, up to a
  money cap.
- Standalone `autopilot implement` and detached jobs still use the project-wide run lock; the
  per-task lock is taken by the pool.
- The final PR is opened with `gh` (GitHub). For Azure DevOps, open it from the pushed integration
  branch yourself.

## A configuration example

`autopilot pipelines list` prints the pipeline a project's `pipeline` setting picks (here the default,
`simple`; the other one is `full`):

```text
simple  Simple
  Triage the item, run the builder once, review the change (a second build round and review when the reviewer asks for changes), approve it with the gate (build and tests) and publish a draft pull request. The default.
  steps: triage > spec > code > goal-check > review > approve > draft-pr
```

An excerpt of `.autopilot/autopilot.json` (the file is merged over the defaults, so only what you change
is needed; the full list of settings is in [POOL.md](POOL.md)):

```json
{
  "pipeline": "simple",
  "pool": {
    "onFailure": {
      "steps": {
        "testFailure": { "retries": 2 }
      }
    }
  },
  "roles": {
    "implementer": { "timeoutMinutes": 90 }
  }
}
```

- `pipeline`: which built-in pipeline the project runs (`simple` or `full`, see `autopilot pipelines show <id>`). `full` writes a failing test first, reviews in two deep rounds, runs the security detectors in the gate and hands the published branch to the pool merge and its check ([ADR 0152](adr/0152-the-full-pipeline-runs-two-review-rounds-security-detectors-and-hands-off-to-the-pool-merge.md)).
- `verify.environments`: the environments a person verifies after a merge, `["dev"]`, `["prod"]` or both (labels `verified:dev`, `verified:prod`).
- `verify.deployedCommitCommand` (optional, ADR 0169): a map from `"dev"`/`"prod"` to a command as an argument list that prints the deployed commit, for example `{ "dev": ["scripts/version.sh"] }`. `schedule tick` runs it; a merged task whose merge commit is in that commit gets the label `deployed:dev` or `deployed:prod` and a history line. It never sets `verified:*`.
  The Pipeline stepper shows a Verify stage only for these; the default `[]` means no Verify stage.
- `verify.checkCommand`: optional, per environment, the project's own check after a deploy ([ADR 0170](adr/0170-autopilot-runs-the-project-check-after-deploy-and-never-deploys.md)).
  Autopilot runs the check; it never deploys.

  ```json
  "verify": {
    "environments": ["dev", "prod"],
    "checkCommand": { "dev": { "args": ["./scripts/smoke.sh", "dev"], "timeoutSeconds": 120 } }
  }
  ```

  - `args` is the executable and its arguments as a list (no shell); `timeoutSeconds` defaults to 300. A plain name is looked up on
    the PATH, a relative path is a file of the project folder. On Windows a program that is a batch file (`npm`) and what it starts
    do not look in the current folder: a batch file or an npm script names a script there as `.\check.cmd` ([ADR 0338](adr/0338-a-program-is-started-by-the-full-path-the-path-gives.md)). The command starts in the
    project folder with `AUTOPILOT_TASK_ID`, `AUTOPILOT_MERGE_COMMIT` and `AUTOPILOT_ENVIRONMENT`.
  - Labels on the task: `deployed:<env>` says the change is deployed to that environment (set by the deploy detection, whose
    setting is `verify.deployedCommitCommand`, or by hand). `schedule tick` then runs the check once, with no agent run. Exit code 0
    sets `verified:<env>` (prod also `verified:dev`) and a history line "Check <env> passed"; Done follows the usual rules. A
    non-zero exit or the time limit sets `verify-failed:<env>`, not `verified:<env>`, and a history line with the end of the output
    (redacted); the Verify chip of that environment is red with that text and the task stays in Verify. A failed check files no task.
  - The check does not run again on later ticks. **Check again** on the task (button, or `POST /api/projects/{key}/tasks/{id}/check-again`
    with `{ "stage": "dev" }`) runs it again; a pass removes `verify-failed:<env>` and sets `verified:<env>`.
  - An environment without `checkCommand` keeps the manual Verify: nothing runs, and a person sets `verified:*` with "Works on dev" / "Works on prod".
- `pool.onFailure.steps`: the retry table by kind of failure (`network`, `usageLimit`, `testFailure`,
  `goalCheck`, `agentFailure`, `mergeConflict`, `timeout`, `helperFailure`, `transientLock`); `retries` is 0 to 3 and
  `waitMinutes`, at least 1, is how long the pool pauses when no reset time is known. A kind without a row uses
  `pool.onFailure.retries`. `helperFailure` (a master or triage run without an answer) and `transientLock` (a file in
  use or a git lock) default to 2 tries after a short pause that never use the task's retries;
  `pool.onFailure.maxHelperPauses` (default 3) caps the pool pauses in a row one task's failing master may cause.
- `roles.<role>.timeoutMinutes`: how long one agent run of the role may take, 1 to 1440 minutes; the default is
  60 for the implementer and 30 for the other roles.
