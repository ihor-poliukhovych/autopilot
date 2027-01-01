# Decisions

Short records of choices made while building Dev Autopilot. Newest at the bottom.
Status is one of: proposed, accepted, rejected, superseded.

Decisions D-001 to D-025 moved to `docs/adr` (see `docs/adr/README.md` for the D-number to ADR mapping).

## D-026 Front-end repositories are detected as front-end repositories (accepted, 2026-11-29)

Four parts, one per task (328, 329, 327, 325), so a person adding a front-end monorepo gets settings that fit it.

### Part 1: build commands follow the workspace tool, install once, and include lint and type check

The add-project flow proposed `npm ci && npm run build` and `npm ci && npm test` for a front-end monorepo
only because the two scripts existed, both with high confidence. In an nx workspace `nx build` without a
project builds one project only, the install ran twice per check, lint and type check were missing, and a
test command that ran no test passed like a green one.

Decision: the package manager comes from the manifest's `packageManager` field, else from the lock file
(pnpm, yarn, bun, npm). With nx, turbo or lerna, a missing root script, or one that hands a target to nx
without a project name, becomes the tool's run over every project (`nx run-many -t build`, medium
confidence, the "affected" variant as another choice); a `pre<target>` script still runs first. Lint, type
check and format check scripts are appended to the build command, so the gate runs them after the build and
the person can edit or remove them in one field. The install is part of the build command only; the test
command runs in the same checkout after it. The doctor's test check is a warning when the output does not
say that any test ran. .NET, Python and the other stacks are unchanged.

Consequences: a lint or type check failure shows as a failed build. A separate gate step per check, with its
own result, is a later change.

### Part 2: writable and risk paths follow the workspace layout and the stack

For a front-end monorepo the add-project flow proposed only `apps/**` as writable, while most shared code
was in `libs/`, and did not say which top folders it skipped. Its risk paths had .NET patterns
(`**/web.config`) and name patterns (`**/*Auth*.*`, `**/*Security*/**`) that also block UI components such
as `AuthButton.tsx`, and missed the files front-end teams guard.

Decision: every workspace folder (`workspaces` in `package.json`, `pnpm-workspace.yaml`, `lerna.json`)
and the conventional `libs/` and `projects/` folders are writable; a warning lists the top folders that were
left out. A repository without a .NET stack gets no .NET-only risk rules and the authentication and
security convention as folders named exactly `auth` and `security`. Node risk rules cover `.npmrc`, yarn
and pnpm settings, `nx.json`, `project.json`, `angular.json`, `turbo.json`, `lerna.json`, the root
`tsconfig` files, ESLint and Prettier settings, lint-staged, `.husky/` and the Node version pins. Each
proposed risk pattern says how many files it matches now. .NET repositories keep their rules.

Consequences: an auth component outside an `auth` folder is no longer guarded by the convention in a
front-end repository; the person adds a pattern when the team keeps such code elsewhere.

### Part 3: detection, checks and runs use one base commit, origin when the local base is only behind

The add-project flow detected from the working tree of whatever branch was checked out, while the checks
ran on a local base branch hundreds of commits behind origin. The lock file and the rules documents were on
origin only, so the build check failed with an npm usage text and nothing named the stale branch; the fix
offered was a `git branch -f` command to run by hand. A base that existed only on the remote was used
without a word, so the two cases behaved differently. Task 185 had chosen to warn and keep the local
branch, to stay safe offline, for local-only branches and for unpushed local commits.

Decision: the base commit is `origin/<base>` when the local branch is behind it and has no commit of its
own (its commits are all in origin), else the local branch, else the remote-tracking branch. Nothing is
fetched and the local branch is never changed. The analyzer lists and reads the files of that commit
(`git ls-tree`, `git show`), says which ref it read, and reads the working tree only before the first
commit with files. The doctor and the pipeline use the same commit and say when it came from origin. A
local branch with its own commits is kept; the doctor then warns, and a failing build or test check names
the stale base as the likely cause first and suggests pushing or merging. This supersedes the "local branch
only, with a warning" choice of task 185 for the ancestor case; the other cases keep it.

Consequences: a new commit on origin reaches the runs after a `git fetch` without updating the local
branch. The pool's integration branch is resolved by its own code and is not affected.

### Part 4: the base branch proposal lists the long-lived branches and follows the rules document

The add-project flow proposed only the remote default branch, with high confidence, for a repository whose
origin/HEAD is the release branch while the team branches from and opens pull requests into a development
branch, as its rules document says. Nothing hinted that a second long-lived branch exists, so agent
branches and drafts would target the wrong branch.

Decision: the candidates are origin/HEAD, the long-lived names (`main`, `master`, `develop`,
`development`, `dev`, `trunk`), the release branches and the checked-out branch, shown as the other
choices. A rules document on the default branch (`CLAUDE.md`, `AGENTS.md`, `CONTRIBUTING.md`, the pull
request template, `README.md`) that names an existing branch to branch from or open pull requests into is
the proposal, cited with high confidence. Otherwise a long-lived branch with at least 3 merges in the last
90 days and more than twice as many as the default branch is proposed at medium confidence; else
origin/HEAD. With more than one long-lived branch the confidence is at most medium, the evidence lists
them with their merge counts, and the wizard asks the person to confirm.

Consequences: a repository with both `main` and a quiet `develop` now asks once which one is the base.

## D-027 Agent commands, test file patterns and tool checks follow the detected stack (accepted, 2026-11-29)

A new project for a front-end repository got the .NET defaults in three places: the implementer could run
only `dotnet build`, `dotnet test`, `git diff` and `git status`; the gate counted only `tests/**` and
`*Tests.cs` files as tests, so "a source change must come with a test change" could never be met; and the
first-run checks looked for `dotnet` but not for Node or the package manager.

Decision: the analysis derives all three from the stack it detects (package.json, the `packageManager`
field, lock files, tsconfig, tool config files, solution files). A Node project allows the package
manager's install, run, test and exec commands, `node`, the lint and type check scripts and the tools it
uses (tsc, eslint, vitest, jest, playwright, nx, turbo, ...), plus the read-only git commands. Its test
files are the specs next to the code (`**/*.test.*`, `**/*.spec.*`), `__tests__`, snapshot, e2e and test
folders; only patterns that match an existing file are kept, and when none does the analysis warns. Doctor
checks the tools the stack needs, and compares node and the package manager with the version range from
`engines`, `.nvmrc`, `.node-version`, the `packageManager` field or the pipeline files: a mismatch is a
warning. It also warns when the implementer may run none of the stack's commands, and when no file matches
the test patterns while a test change is required. The wizard and the settings page show both lists as
editable fields, with the evidence. A folder with only .NET, or with no recognised stack, gets exactly the
old defaults.

Consequences: a front-end project can install, test, lint and type check from its first run, and its specs
count as tests. The configured build and test command lines stay allowed on top of the list, as before.
An install smoke test and a workspace tool version check are not part of this change.

## D-028 GitHub CI builds every PR but runs the tests only by hand, for a few days (superseded by ADR 0106, 2026-11-29)

Context: the full suite takes over ten minutes per run on the GitHub runners, and it fails now and then on
timing alone, so each PR into main waited a long time. Human asked to pause the tests there.

Decision: the `windows-latest` and `ubuntu-latest` jobs still run on every PR and push to main, and they still
build, so the required checks of main stay as they are. The test step runs only when the workflow is started
by hand (Run workflow). Before a PR goes into main, the affected test projects run locally and must be green.

Consequences: a PR into main is checked in about three minutes. A test that fails only on Linux or on a slow
machine is not caught until someone runs the workflow by hand. Undo this by removing the `if:` on the Test
step in `.github/workflows/build.yml`.

## D-029 The gate runs failed tests once more, alone, before a failure counts (accepted, 2026-11-29)

Context: with four tasks running, the machine is loaded and tests that depend on timing fail on a clean
checkout of a good branch. The gate rejected the change, the task was retried from scratch and then parked:
on 29 Nov tasks 455, 437, 454, 436 and 524 (six attempts) lost about an hour each this way, and the pool
finished fewer than ten tasks that day.

Decision: when the full test run of a checkout fails and its TRX files name at most 10 failed tests (and
the summary counts no more failures than that), the gate runs only those tests once more, with a
`--filter` on their full names. When all of them pass, the run counts as green and the gate log lists them
as flaky. When any fails again, or a name cannot go into a filter safely, the failure stands. Builds,
non-dotnet test commands and configured test reports are unchanged.

Consequences: a change that breaks a test only now and then can pass the gate; the flaky names in the gate
log are the trail. Fixing the flaky tests themselves stays task 524.

## D-030 Steps of a task's run are stored in a table its store creates, not in a numbered migration (accepted, 2026-11-29)

The Pipeline page needs the run log by stage and the cost of each agent run (tasks 451, 366, 452), and nothing
stored them: `TokenUsage` lived only in memory and the cost the CLI reports (`total_cost_usd`) was not read. The
owner approved a new table. A numbered migration bumps the version of the shared workspace database, and an
older binary refuses a newer database, so a UI-only deploy with a migration stops the running pool.

Decision: one row per step of a task's run in `agent_runs`: role (triage, implementer, reviewer, conflicts, gate,
publish, merge, master), round, attempt, pool run id, start and end time, success, the four token counts, the
cost in US dollars as the CLI reports it (null when it reports none), model and error. A step is written when it
starts and finished when it ends, so a running step has no end time. Gate, publish and merge are the harness's
own steps: zero tokens and cost 0. `AgentRunStore` creates the table with `CREATE TABLE IF NOT EXISTS` and the
schema version stays as it is. A failing write never stops a run.

Consequences: a UI-only deploy stays safe while an older pool runs, and the older pool simply stores no steps. A
later numbered migration may take over the same `CREATE TABLE IF NOT EXISTS` once every binary is updated. The
amounts are API-price equivalents, not a bill.

## D-031 The Pipeline panel loads the log and cost of the selected task only (accepted, 2026-11-29)

The run log by stage and the Cost block (task 366) come from the stored steps (D-030). The task list of the
Pipeline page has one card per open task (more than a hundred), so building them into every card would read
the steps of every task on each refresh.

Decision: a separate read `GET /api/projects/{key}/tasks/{id}/steps` returns the log and the cost of one task,
and the panel loads it for the selected task when it is picked and on each refresh. The log has one collapsible
block per stage (Qualify, Implement, Review, Gate, Merge); consecutive steps of one stage share a block, so a
second attempt starts new blocks and the newest stage is last and open. A failed step is marked and opens its
block. The Cost block shows the total, the token sums and one row per step; a step whose CLI reported no cost
reads "n/a", and the block says the amounts are API-price equivalents, not a bill. A task with no stored steps
keeps the short log of its last run.

Consequences: the list stays as fast as before; the panel costs one small read per refresh.

## D-032 Stepper sub-steps come from the stored steps and the pool slot, not from a pipeline definition (accepted, 2026-11-29)

Every sub-step of the Pipeline stepper was a fixed name that never left pending. Task 452 waited for the
pipeline definitions of task 458 to know which steps exist, so it stayed at the end of the queue.

Decision: the stages stay the task's lifecycle (Start, Qualify, Implement, Merge, Verify dev, Verify prod,
Done). Their chips are our own pipeline's steps: Qualify has Triage; Implement has Implementer N, Review N,
Conflicts, Gate and Publish; Merge has Waiting to merge and Merge into pool branch. A stored step (D-030) gives
a chip its state (done, problem, or current while it runs) and its time; a second attempt adds chips with
"(attempt N)". When no stored step runs (an older pool stores none), the stage the pool writes on the task's
slot (`PoolStages`) lights its chip and the steps before it count as done; "waiting to merge" always comes from
the slot. The chips not reached yet stay pending. For a task the pool ran, Verify dev and Verify prod show
"Not run by the pool" dimmed. The current chip pulses, and while one is current the panel refreshes every
4 seconds. Task 458 is not needed: when pipeline definitions exist, they can choose which chips a stage shows.

Consequences: the stepper is live today, also with the running older pool. Chips for steps no executor of
ours performs (attack, judge, wait for deployment) are gone.

## D-033 A task's open question is answered in the Pipeline panel with the Inbox card (accepted, 2026-11-29)

A person looking at a needs-human task on the Pipeline page had to go to the Inbox to answer it. Task 567.

Decision: when the selected task waits for a person (its triage is needs-human, or its Qualify dot is a
problem), the detail panel shows the Inbox question card (`needs.js`, `only` the task) above the stepper. It
behaves as in the Inbox: picking an option only selects it, Save stores the answer (and, with the box ticked,
triages the task again and puts it in the pool). The card is kept across the panel's refreshes, so a picked
option and typed text stay. A task whose question is hidden (D-024) or gone shows no card; `needs.js` got a
`quiet` option for that. `pipeline.js` loads `needs.js` only when a task has a question.

Consequences: one question card, two places; a change to the Inbox card shows on the Pipeline page too.

## D-034 Tests do not count toward the gate's size limits (accepted, 2026-11-29)

Context: the gate limited a change to 6 files and 300 test lines, and the file count included test files. A
task that added good tests was rejected for its size, or had to cut its tests to pass; more tests never make
a change riskier.

Decision: `gate.maxFilesChanged` counts only files outside `gate.testPaths`, and `gate.maxSourceLinesChanged`
counts only lines outside them, as before. The test line limit (`gate.maxTestLinesChanged`, rule
`scope.test-lines`) is removed from the gate, the config, the settings page and the docs. The gate report still
shows the test files and lines as facts.

Consequences: a change can carry any number of tests. An old `maxTestLinesChanged` key in a project's
`autopilot.json` is ignored.

## D-035 Tasks that reach the gate with the same base share one base run (accepted, 2026-11-29)

Context: the gate builds and tests the base and the branch of each task on clean checkouts. The base result
is cached by tree, but only once a run has finished. With four agents, two or three tasks often reach the
gate together with the same base, and each ran the full suite on it next to the others: up to six suites at
once on one machine. That made the gate take about twenty minutes and made timing-dependent tests fail.

Decision: a base run in progress is shared inside the pool process, keyed like the cache (tree, build and
test commands, tool version). A second task with the same base waits for that run and takes its result,
with a line in its gate log. When the shared run fails, is stopped or has no test counts, the waiting task
runs the base itself.

Consequences: tasks with the same base start their branch run later, but the machine runs one base suite
instead of several. Runs in different processes (two pools, or a CLI gate next to the pool) do not share.

## D-036 One detail panel for the Tasks and the Pipeline page, in the look of the earlier Autopilot Pipelines panel (accepted, 2026-11-29)

The Tasks page and the Pipeline page are two lists with their own filters, but each drew its own detail on the
right, so a task looked different depending on where it was opened. Ihor asked for one panel, and for the
Pipeline part to keep the look of the earlier Autopilot Pipelines panel, which he likes.

Decision: the detail on the right is one component (`detailPanel` in `pipeline.js`) on both pages. It has the
task number large, the title and the meta line, then the tabs Task, Pipeline and System diff. Task is the
Tasks page's own detail (triage, text, comments, history). Pipeline is the stepper with live sub-steps, Result
and Note, the question card, Cost and Log. It shows only when the task went through the pipeline: a run, a job,
a triage or pool entry (the card is not "outside autopilot"), or stored steps. System diff shows when a diff
page exists. Opened from Tasks the panel shows Task first; opened from Pipeline it shows Pipeline first (System
diff while a draft waits at Merge, Task for a task with no run). Nothing else differs. On the Pipeline page the
tab is kept in the address (`/task`, `/diff`), and a refresh leaves an open Task tab alone, so its form keeps
what is typed. The Pipeline tab follows the earlier panel's layout: stations on one track, green where the task
has passed, a ring around the current one, small pills for the steps, and labelled sections "Cost ... at API
prices" and "Log". It uses this app's colour tokens, so light and dark both work.

Consequences: a change to the panel shows on both pages. The Tasks page loads no extra list for the panel: the
card comes from its list, and the steps from one small read. A task opened by address beyond the loaded page of
the list reads its own card (`GET /tasks/{id}/card`).

Changed by D-123: the three tabs always show.

## D-037 Failed attempts are counted in the workspace, and the master reads the gate's findings (accepted, 2026-11-29)

Context: task 524 ran eight attempts although `pool.onFailure.retries` is 1. The pool kept the count in the
memory of one run, so every restart, and every time the task was picked again, gave it fresh retries. The
pool master also got only "The merge gate rejected the change (1 finding(s))", so its notes for the next
attempt were general ("fix the flakiness properly") instead of what the reviewer had asked for.

Decision: the failures that use up a retry are stored per task in the workspace (table `pool_task_failures`,
created by the pool state store like D-030). A run starts from that count, a second merge conflict counts
the same way, a merge clears it, and a person who puts a parked task back gives it its retries again. A
rejection message lists each gate finding with its rule, and, when the reviewer asked for changes, the
reviewer's findings, so the master and the parked reason name what was wrong.

Consequences: a task that keeps failing is parked after its retries, whatever happens to the pool process.
Counts made by older binaries were not stored, so tasks start from zero once.

card comes from its list, and the steps from one small read.

## D-038 Autopilot mode is one switch for the whole workspace, in the site header (accepted, 2026-11-29)

Context: Autopilot mode (tasks 359 and 361) was the per-project key `pool.master.answerHumanQuestions`, with a
pool-level override of the same name, and could be turned on only by editing `autopilot.json`. The owner wants
one switch for the whole account: turning it on turns it on for every project, and it lives in the site header,
not in one project's settings.

Decision: the mode is the workspace setting `pool.autopilotMode` (table `workspace_settings`).
`GET`/`PUT /api/autopilot-mode {enabled}` read and switch it; the response names the source and the
`stayHuman` categories of the projects. The pool resolves `answerHumanQuestions` from it with source
"workspace". The workspace switch wins; there is no project or pool-level override of the mode any more, and
`stayHuman` stays per project (and in the pool override). The old project key counts only while the switch was
never set, so nothing changes for a pool that still runs an older build. The pool moves the old key to the
switch and removes it from `autopilot.json` when it starts (`AutopilotModeMigration`); turning the mode off in
the UI also removes the old key from every project, so an older pool stops answering too. Nothing writes the
old key any more.

The switch is a pill in the site header, on every page. Turning it on needs `AUTOPILOT` typed exactly or the
button held for 2 seconds; turning it off ("Back to normal") needs nothing. The Pool page shows the state: the
"Autopilot mode" badge with Back to normal, or one line saying it is off. After a confirmed switch-on,
`warp.js` draws light streaks for 2 seconds on a transparent canvas (theme colours, clicks pass through, a key
or click skips it, a 0.3 s fade under prefers-reduced-motion).

Consequences: one place holds the mode for every project. Until the running pool is restarted with this build
the old key stays in `dev-autopilot`'s `autopilot.json`; the header shows the mode on (source "project") in the
meantime. The animation is decoration only: if it fails, the mode is already saved.

## D-039 The self-check of Autopilot mode is read-only and lives in the pool run (accepted, 2026-11-29)

Context: in Autopilot mode nobody watches the pool, and problems (no merges for an hour, tasks failing one after
another, idle slots) were noticed only when a person asked for a status (task 431). The person split the task:
first the timer and the read-only checks, then the banner, the automatic actions later.

Decision: `PoolSelfCheck` runs inside the pool run loop, once per `pool.selfCheckMinutes` (default 20, at least
5, `ConfigLoader` refuses less) and only while Autopilot mode is on (the workspace switch, D-038). It is
plain code with no model call. It checks: running or paused; idle slots and why (file overlap, dependencies,
empty queue); time since the last merge (a warning after 1 hour, a problem after 2, only while tasks run or
wait); tasks parked in a row since the last merge (3 is a problem); tasks parked since the last check; the
daily agent runs and the usage cap. Each check appends one `SelfCheck` pool event whose detail is
"Self-check: verdict. facts. Why: reason. Action: action.". The status API reads the newest one back; the Pool
page shows a compact line in the live block, and a banner with the reason and the suggested action only for a
problem. With no check for two intervals the line says the pool may not be running. The check changes nothing:
re-queueing parked tasks and pausing on repeated failures stay a later task, with undo.

Consequences: the running pool picks the check up only after it is restarted with this build. An old binary
that reads a run holding a `SelfCheck` event would fail to parse it, so the pool and the UI must be updated
together.

## D-040 The Claude Code sign-in is shown and renewed from Settings, by the person in a console window (accepted, 2026-11-29)

Context: every agent run uses the Claude Code sign-in of the computer (`claude` on PATH, its config folder in
the user profile). On 29 Nov 2026 that account hit its 5-hour limit while the person had already signed in to
another account in the desktop app; the pool kept the old one and nothing on the site showed which account it
used.

Decision: the Settings page has a "Claude Code account" group. `GET /api/claude/account` runs
`claude auth status` with the same program the agent runs start and returns only `loggedIn`, `email`,
`subscription`, `plan` and a problem text, never tokens or organisation ids. `POST /api/claude/login` opens
`claude auth login` in a console window of its own (Windows only; elsewhere it returns the command to run).
The person signs in there and in the browser; the UI never sees a password or a code. The page then reads
the account every 3 seconds for up to 5 minutes until it changes. A sign-in form inside the page was rejected:
it would have to pass the login link and code through the UI.

Consequences: the sign-in is per computer, so the group is the same on every project. The running pool picks
up a new sign-in on its next agent call, without a restart. Pausing the pool on a usage limit and offering the
sign-in from that banner is task 569 (after 209).

## D-041 A usage limit or a lost sign-in pauses the pool from any agent, as one Inbox item (accepted, 2026-11-29)

Context: on 29 Nov 2026 the Claude Code account hit its 5-hour limit. The pause on a usage limit (task 209)
did not start: Claude Code wrote "You've hit your 5-hour limit", and the classifier only knew the exact phrase
"hit your limit". Triage and the pool master never checked their own errors at all. In six minutes the pool
parked 95 tasks (failed retries, "could not be triaged", "the master did not decide", and every task that
depended on them) and the Inbox got an item for each (task 569).

Decision: `UsageLimit` matches "hit your ... limit" with up to two words in between (5-hour, weekly, Opus). The
same pause is used whichever agent meets the error: the implementer, triage (a missing triage result whose
error is an infrastructure error), the pool master answering a question (`MasterAnswer.Failure` carries the run
error) and the pool master looking at a failure. The task stays in its place in the queue, no retry is used,
and the pool waits until the reset time in the message. While the pool is paused by itself, the Inbox shows one
"paused" item for the whole pause instead of one per task; a pause a person set is not shown there. When the
pause is about the account (`PoolPause.AccountProblem`: usage limit or sign-in), the pause block on the Pool page
and the Inbox item offer "Sign in with another account" (D-040).

Consequences: the running pool keeps the old behaviour until it is restarted with this build. Tasks parked
before this change stay parked; they are put back with `autopilot pool unpark`.

## D-042 The Tasks page is one table, and the shared panel opens only for an opened task (accepted, 2026-11-29)

Context: the Tasks page kept the task tree in a 420px column and always showed a task on the right, picking the
first one when none was asked for. The redesign mock-up drawn for task 436 shows the Tasks page as a table across
the page, capped at 1440px and centred, and the task panel beside a narrow list once a task is opened. The person
had decided that the stats strip shows the existing counts in one row and replaces the "N open" text.

Decision: the Tasks page is a table with the columns Task, Triage, Autopilot steps, Labels and Last
(`tasks-table.js`). Groups are rows with a chevron, "group · N tasks" and a progress bar; their tasks sit indented
under them, and a collapsed group hides them (the same remembered state as before). The steps column shows the
task's seven dots from its pipeline card and one line with the current step and what waits there ("Merge · Review
draft"); a closed task, which only the tree knows, shows "Done · closed". The page has no title: the stats strip
(All, Needs a person, Agent-ready, Not triaged, Stale triage, with counts) is also the triage filter, the actions
(Refresh, Group, + New task) sit on its right, and the search row is under it. Without a task in the address
nothing is selected and the table takes the page. A click on a row (or Enter) opens the shared panel (D-036) on the
Task tab, puts the task in the address and narrows the table to number, title, steps and age; Close goes back. Rows
keep the checkboxes and the selection bar, and a row dropped on a group row moves there. The whole table asks for
the list without a page size, so every open task has its triage and steps; a filter still pages the flat list. The
colours are this app's tokens; the mock-up's own palette is not copied.

Consequences: the Tasks page no longer draws the shared tree component (`tree.js` stays for Knowledge and keeps
`expandedStore` and `canMoveTo` for the table). A task dropped on the table's header row leaves its group, as the
tree's root did. Below 900px an open task hides the list, and Close brings it back. At 375px a row is a card with
44px targets.

## D-043 An open page reloads itself after a deploy (accepted, 2026-11-29)

After a UI deploy, Ihor saw the old Pipeline panel until he reloaded without the cache. The page files already go out
with `Cache-Control: no-cache` and an ETag, so a normal reload revalidates them. But this is a single-page app: moving
between pages changes only the address after `#`, so an open tab never loads its modules again.

Decision: `/api/state` names the build of the page files (`build`, a hash of the embedded `wwwroot`). The page
remembers the build it started with and checks it every minute and when its tab becomes visible again. After a deploy
it shows a banner with "Reload now" and reloads by itself at the next page change, so nothing typed is lost.

Consequences: a deploy reaches an open page within a minute and one page change; the page files keep `no-cache` and
the ETag (a test checks both).

## D-044 "Running only" counts the tasks the pool runs (accepted, 2026-11-29)

"Running only" on the Pipeline page showed "Nothing to show" while the pool ran four tasks: it knew only background
jobs, and the pool runs its tasks in its own process, not as jobs.

Decision: the task list returns `poolRunning`, the pool's running slots with their stage, attempt and stage start.
The page treats those tasks as running, like a job: they pass "Running only", sort first, and their row shows the
stage and how long it has run.

Consequences: one more read of the pool slots per list read (a small table).

## D-045 Opening a task never moves the list (superseded by D-083, 2026-12-04)

In a long Pipeline or Tasks list, a click on a task opened its panel at the top of the right column, far above the
row. A panel taller than the screen does not stick, so nothing seemed to happen until the person scrolled up, and the
Pipeline page rebuilt the whole list on every click.

Decision: a click marks the new row and leaves the other rows alone. The panel opens level with the view (16 px under
the top of the screen, never above its column), and the page does not scroll. The detail column has
`overflow-anchor: none`, so the browser does not shift the page when the panel grows or shrinks. A refresh keeps
the offset and the scroll.

Consequences: after scrolling back up, an open panel stays where it was opened until the next task is picked.

## D-046 The panel lists a task's questions compactly; only the open one is expanded (accepted, 2026-11-29)

The Pipeline panel showed the full answer card even for a question that was already answered and only waited for
triage, and it showed nothing of the earlier questions of the task.

Decision: the steps read returns the task's questions from its history: each needs-human triage is a question, and
the first "Answer to the triage question" comment after it is its answer. The panel lists every answered question
on one line (question, then the answer after an arrow). Only an open question is expanded and highlighted, with the
Inbox answer card. A question answered but still waiting for triage shows as a line, not as a card (`openOnly` in
`needs.js`). The Inbox is unchanged.

Consequences: a tracker task has no question history here (its questions live in the tracker).

## D-047 Pages that read themselves show one live indicator; the Pipeline header loses its links (accepted, 2026-11-29)

The Pipeline page header had Inbox and Runs links and a Refresh button that the owner did not want, and it read the
list again only while a run was active. The Pool page had its own "updated ... every 10 s" text and button.

Decision: one shared component, `liveIndicator` in `dom.js`: "Updated hh:mm:ss · every N s", a dot that beats on
each read (red when a read failed), a bar that fills toward the next read, and a small refresh icon that spins while
it loads. It reads every N seconds and skips a read while the tab is hidden. The Pipeline page reads every 10 s with
it and keeps the selection, the open tab and the scroll across reads. The Pool page's stats strip uses it too. The
Inbox and the Tasks page do not read themselves on a timer (Tasks only while a run or triage is active), so they
keep what they have. The coming design restyles the component; pages only call it.

Consequences: the Pipeline list is read every 10 s even when nothing runs.

## D-048 The Tasks page keeps the centred page width (accepted, 2026-11-29)

At about 1885 px, the header and the tab bar sat in the centred 1400 px column, but the Tasks page did not: a rule
made its main column full width. The list with an open task started at the left edge of the screen, the panel and
its Close button went to the right edge, and the five count chips wrapped onto two lines in the 380 px list.

Decision: the Tasks page uses the same centred width as the header and every other page. The table fills that width
and no more. With a task open on a screen 1200 px or wider, the list column is 520 px, so the count chips stay on one
line; below that it stays 380 px. This replaces the earlier "Tasks uses the full width" rule.

Consequences: on a wide screen the Tasks page has side margins like the other pages.

## D-049 Run pool says what a pause does: Resume and run, or wait until the reset time (accepted, 2026-11-29)

Ihor pressed "Run pool" while the pool had a person pause. The started pool saw the pause and stopped at once, and
the page said nothing.

Decision: the server does not start a run that would stop at once without saying so. With a person pause, a plain run
is refused with the reason, and the button reads "Resume and run": it lifts the pause, then starts. With a timed
pause (a usage limit, or a tool that failed) that has not passed yet, Run is disabled. The page shows "Paused until
hh:mm: <reason>" next to it, and the server refuses a run until then, even with resume. A timed pause whose time has
passed does not block a run; the pool lifts it itself.

Consequences: a person pause is lifted by one deliberate click on "Resume and run" (or "Resume now").

## D-050 The new look: design tokens, Overpass and one shared base for every page (accepted, 2026-11-29)

The owner found the Autopilot UI much worse than the reference design: warm paper colours, mixed button styles, filters on
two lines, pages wider than the header. A Claude Design mockup was made and checked (#570 to #574).

Decision: the UI takes the design's colour tokens under short names (`--page`, `--raised`, `--line`, `--blue`,
`--link`, `--green`, `--amber-text`, `--red`, `--violet`, ...), with one change: light `--faint` is `#6f6d6b` because
the reference `#8a8886` fails AA. The old token names are removed, not aliased. Fonts are Overpass and Overpass Mono, with a
one-character `Sep` face first in every proportional stack because Overpass draws the middle dot with zero width.
Buttons are four kinds (secondary by default, primary, outline pill, link-like); `ghost` is gone. Filter chips, the
sortable header and status dots are shared helpers in `js/ui.js`; the live indicator stays in `dom.js` (D-047) and
takes the new style. The header, the tabs and every page share one centred 1440px column (16px side padding at
phone width). Pages adopt the helpers in parts 2-5; `docs/knowledge/ui/look-base.md` lists them.

Consequences: the app serves Overpass and Overpass Mono itself (`wwwroot/fonts`, latin subset, variable weight, OFL),
because the content policy forbids Google Fonts. Dark `--red` (the reference value) is 4.25:1 on
`--surface`; red text stays bold or next to an icon.

## D-051 "I merged it" / "I rejected it" only for single-task drafts (accepted, 2026-11-29)

The panel offered "I merged it" and "I rejected it" on every task with a run. For a pool task they make no sense:
the pool merges the task into the integration branch, and a person merges the final PR. Ihor accepted the
recommendation to keep them for single-task drafts and hide them for pool tasks.

Decision: a card says `byPool` when the pool run log names the task or the task is in the pool. For such a task the
panel shows the run log link and the line "The pool merges this task into the integration branch; a person merges
the final PR", without the buttons. A single-task draft keeps both buttons; they still record the person's decision
that moves the draft past Merge and feeds "Person agrees with gate".

Consequences: the Runs page's run view still has the buttons for every run.

## D-052 The Inbox: two groups, one open question, the master's answers of today (accepted, 2026-11-29)

The Inbox was a list of cards with a detail pane, unlike the reference design (#573, part 4 of D-050). It is the first
page a person opens.

Decision: the Inbox has two panels. "Waits for you" lists, oldest first, a pause the pool set itself (with "Sign in
again" when the account is the problem, and "Resume now"), parked tasks with their reason and "Retry" (unpark), and
the questions. Only one question is open: the oldest, or the one a person opened with "Answer". It is drawn on
`--q-bg` with numbered options and the Recommended chip; a click on an option only selects it, "Save answer" saves it
with "answer-and-continue" (the answer goes to the task as a comment, the task goes in the pool, triage runs again).
"Answered by the master" lists what the pool master answered today, newest first, each with Undo; it reads the new
`GET /inbox/answered`. The page reads itself every 10 s with the shared live indicator. What leaves the Inbox does not
change: an answered question, a question of a task that waits for an open task, and a parked task whose question was
answered (`InboxApiTests`).

Consequences: the Inbox draws its own question card (`inbox.js`); the Pipeline panel keeps `needs.js`. Both store the
same answer text ("Option A: ..."), though the Inbox shows the options as 1, 2, 3.

## D-053 The Tasks page: shared filter chips over the loaded list, list 1 : panel 2 (accepted, 2026-11-29)

The Tasks page had its own head (count buttons, Refresh, a search that asked the server for a paged flat list) and,
with a task open, a fixed 520 px list beside the panel (D-048). The Task tab was a stack of cards with an always-open
edit form. Part 3 of D-050 (#572) brings it to the reference design.

Decision: the head spans the page above the list and the panel: the counts (still the triage filter, plus "In the
pool"), the live indicator in place of Refresh (it reads every 5 s only while a run or a triage job is active), Group
and "+ New task". Under it one row of the shared filter chips (State, Triage, Step, Label, Parent), "Flat list", Clear
and the search. The page reads every open task and the tree once; the chips, the search and the sort (the shared
header) work on that copy and send no request, and a filtered tree keeps the groups that hold a match. The page opens
on State = Open; Clear goes back to that. With a task open the grid is `minmax(380px, 1fr) minmax(0, 2fr)` inside the
centred width (this replaces the 520 px list of D-048; the counts no longer sit in the list), and the list is the
compact one: id and updated, a two-line title, the step dots. The Task tab shows actions (Edit, Triage again, Close
task, Start now, Add to pool), the facts (state and triage, labels, parent, depends on, created and updated), the
triage reason, the description, the comments and the history. Edit opens the old form in place.

Consequences: the paged `GET /tasks?pageSize=` stays in the API but the page no longer uses it. The run chip is only in
the header. `editTaskForm` in `tasks.js` is the one hook the task-edit tasks (#371, #378-#382) replace.

## D-054 The Pool page: the board layout, honest waiting groups and an estimate from the merge rate (accepted, 2026-11-29)

The Pool page had a settings column on the left, a "Working now" sentence, a big hero card and a queue whose
"Waiting for you" counted every parked task (66 at one point), though most waited for another task or for the pool.
Its "about 38 min left" came from the average pace since the run started. Part 5 of D-050 (#574) brings it to the
reference design and takes in #525 (percent done and an estimate) and #523 (say whom each task waits for).

Decision: one function in Core, `PoolWaiting.Classify`, puts every task that waits into one of four groups with a reason
code: waiting for you (a question, an owner-only category, retries used up, a gate finding), waiting for another task
(depends on one that has not merged or did not finish; it names the task), waiting for a slot or for files (queued,
busy slots, a shared hot file) and held by the pool (the master's decision limit, a pause, a triage in another
process). The status API sends the list and the counts; the stepper's "Waiting for you" and the tile count only the
first group, the others are chips next to Running, and the bar has one colour per group (amber only for "you"). The
Inbox drops parked tasks that are not in the first group. `PoolEstimate` (Core, pure) gives percent done (merged of
planned, the bar's numbers), the tasks left divided by the merge rate of the last 3 hours of this run (at least 3 merges,
else "not enough data yet"), a range from the 1 hour and 6 hour rates, the tasks it leaves out, and when the run budget
is reached at the agent-run rate of the last 3 hours. The finish time is whole minutes so two reads match.
The page follows the board: a state bar with the live indicator and Pause pool, the Autopilot mode banner, six tiles,
the progress panel, then Running now (a small four-step stepper per slot) and the queue (each row says what it waits
for, "waits for #N" links to the task) beside the events and "Settings in effect", whose Change opens the old settings
panel in place. It reads again every 10 s. The shell no longer draws its own "N in pool" strip.

Consequences: Run pool, "Resume and run" and the timed pause (D-049), Pause, moving and removing tasks, Put back and
the integration branch block stay as they were. Task links go to the Pipeline panel, not the Runs pages. A new park
reason in `PoolRunner` must get a case in `PoolWaiting` or it counts as waiting for you.

## D-055 The Pipeline page: one table, a compact list beside the panel, the panel with tabs on top (accepted, 2026-11-29)

The Pipeline page was a column of cards in a 340 px list, with its own filter selects, a sort menu and a detail panel
whose tabs sat under the title. Part 2 of D-050 (#571) brings the page and the shared detail panel to the reference
design.

Decision: with no task open the page is one full-width table: Work item (id, title, then owner, labels, branch and the
System diff link), Next (the slot while it runs, else the action button), Autopilot steps (seven 12 px dots joined by
lines, the current one pulses while it runs and is red while it waits, a label under it names the stage and what
happens there), Cost (the sum of the task's agent runs) and Last (time since it moved). The column headers sort (the
shared `sortHeader`, remembered per project); with no column chosen the activity order stays. Above it one bar with
the counts (Needs you is the Inbox count) and the live indicator, then one row of the shared filter chips (State,
Step, Next, Label, Owner), Running only, Clear and the search, with "N of M". Opening a task turns the table into the
compact list (id and last, two-line title, the dots and the label) beside the panel, and the clicked task stays where
it was on the screen. The panel has the tabs Task, Pipeline and System diff at the very top with "Open in a new tab"
and a close button, then the big number, the title, Edit task and Triage again (not on the Task tab, which has its
own), the mono meta line, and on the Pipeline tab: the steps, the questions (one line each, the open one expanded on
the amber background), the run and the decision, Result and notes, the cost (step, start, amount, a total row) and
the log (one track per stage, green where it passed, red where a line failed). The shared base gains `.bar`,
`.stats`, `.filters .search`, `.shown`, `.panel` and the pill dot of `.toggle-pill`.

Consequences: the sort menu, the filter selects and the card list are gone, with their CSS. A rerun over a failed
stage pulses green instead of staying red. The server adds `cost` to each card and the slot to the running pool
entry; nothing in the database changes.

## D-056 The Runs pages are gone; a run address opens its task in the Pipeline panel (accepted, 2026-11-29)

The Runs list (`#/p/<key>/runs`) and the run page (`#/p/<key>/runs/<id>`) repeated what the Pipeline panel shows
since D-036 and D-055, and the owner asked to drop them (#571, which takes over #406).

Decision: `runs.js`, its route and its CSS are removed. Any run address (`runs` or `run`, with or without an id)
redirects: with a run id the router reads the run and opens its task in the Pipeline panel
(`#/p/<key>/pipeline/<task id>`); without an id, or when the run cannot be read, it opens the Pipeline list. So the
pool section's "Last run" link, notifications and old bookmarks keep working without a change. What only the Runs
pages showed moves into the Pipeline: the gate report of the task's last run is a folded "Gate report of run #N"
block in the panel (verdict and high risk, build and tests with the test counts and added skips, the size of the
change, the base commit, the findings, and folded the draft text or why it was rejected, the files and the end of the
build and test log), read from `GET /runs/<id>` when the person opens it; "Person agrees with gate" (n %) joins the
Pipeline stats once a person has recorded a decision. The draft-PR decision buttons were already in the panel (D-051).

Dropped: the run history table (the panel's log and cost cover each task), the raw diff view of a run (replaced by D-069: the System diff
tab and the branch hold it), the Running card with Stop (the panel's job section has Stop), the "gate too lenient /
too strict" counts and the first-pass rate and time-to-merge tiles (unused code). The `/runs` API stays: the Pipeline
page reads its jobs and stats, and the panel reads one run.

## D-057 Projects is the home page again; Update warns about running work and lets the person continue (accepted, 2026-11-30)

The owner did not want the "Needs you" list as the first page, and could not update while the pool ran although they
wanted to decide that themselves.

Decision: `#/` opens the Projects page. The "Needs you" list keeps its behaviour at `#/needs`, linked from the
Projects page. In the UI, **Update** while work runs shows a warning with **Pause the pool** and **Continue anyway**;
the second sends `force: true` to `POST /api/update/start`, and the update log records that the person continued
although work ran. Without that flag the server still refuses, and the command line `autopilot update` keeps refusing.

## D-058 A stored update finding belongs to the build that made it (accepted, 2026-11-30)

The header offered "Update · 4" with a commit older than the running build: the stored finding was dropped only when
the build equalled its head, so any other newer build still showed it for up to a day.

Decision: the finding stores the commit it was compared with. A build with another commit does not show it; the next
page load drops it and checks again (if the daily check is on). Offline, that is one attempt, then the daily rhythm.
Findings stored before this change have no such commit and are checked again once.

## D-059 A restart continues the work: saved edits, finished steps and the implementer's session (accepted, 2026-11-30)

Context: after a restart most tasks started again. Commits survived as `<branch>-attempt-N` and slices went on, but
uncommitted edits were deleted (on Ctrl+C, on a failed implementer run, and by the cleanup after a killed pool),
the implementer and the reviewer ran again even when both had finished, and no run could be resumed because every
`claude -p` had `--no-session-persistence`. Two defects added to it: a pool stopped during the check after a merge
left the unchecked merge on the integration branch, and `autopilot ui restart` killed the whole process tree of the
UI, with a pool started by "Run pool" and its agents.

Decision:
- Uncommitted edits are committed on the task branch ("chore: save unfinished work") before the worktree of an
  unfinished run goes. The commit skips the repository's hooks, a merge in progress is aborted first, and when the
  commit fails after a stop or a dead run the folder stays.
- The run folder keeps a checkpoint (`checkpoint.json`) while a run is unfinished: the finished implementer change
  (by branch head), the finished review, the head that passed the gate, and the implementer session in progress.
  A run on the same head skips the finished steps; the gate always runs again. A rejection, the end of the merge
  step and a changed task text drop it. A run whose reviewer gave no verdict keeps it.
- Implementer runs (one per task, or one per slice) keep their Claude Code session and are resumed with `--resume`.
  The owner chose this knowing the cost: the conversations, with the code the agent read, are stored by Claude Code on
  this machine (`~/.claude/projects`). `pool.retry.resumeSession: false` switches it off. Triage, reviewer, red
  test, fix rounds, conflict runs and the pool master keep nothing, as before.
- The integration merge is made and checked on a detached checkout; the branch moves (`git update-ref` with the old
  value) only after the check passed. A task whose gated head is already on the branch is done without an agent.
- `autopilot ui restart` kills the UI process only. The helper script of an update still kills the UI's process
  tree, because a surviving pool could hold the program files and fail the install; a pool stopped that way now
  continues like any killed pool.

Consequences: the running pool and UI get this only after they are restarted with this build, so that one restart is
done the old way (pause first). A resumed agent may find fewer edits than it remembers; its prompt says to read the
files again. If only the pool process is killed, its `claude` processes may live on for a while; nothing stops them
yet.

## D-060 Images in task descriptions are files in the project's workspace folder (accepted, 2026-11-30)

A task description often needs a screenshot or a sketch: text alone does not say what a screen should look like.

Decision: a person adds an image to a description of a local task by paste, drag and drop or a file picker in the UI
(or `autopilot task add --image <file>`). The bytes are stored as `projects/<key>/attachments/<name>` in the
workspace, and the description refers to them as `![text](attachment:<name>)`. The server makes the name from a hash
of the content and the extension of the detected type, so a name never holds a path and the same image is stored once.
Only PNG, JPEG, GIF and WebP are taken, told apart by their first bytes (no SVG: it can hold scripts), up to 5 MB.

- The upload (`POST /api/projects/<key>/attachments`, the bytes as the body) is a change like any other, so
  `SessionGuard` wants the page's header and Origin, and the session when a key is required. A tracker project
  refuses it. The image is served with `nosniff`, same-origin and its own `default-src 'none'; sandbox` policy.
- Only `attachment:` references are shown as images. A remote image is never loaded: the preview shows it as a link,
  the plain description as the written text. The page's content policy stays `default-src 'self'`.
- The agents get the list of image files in their prompts. The PreToolUse hook denies reads outside the worktree, so
  the run's policy lists the images of the work item (and of the unmerged dependencies triage reads), and the hook
  lets the `Read` tool open exactly those files. No folder, no other tool and no write is allowed by this.

Why not in the database: the agent needs a file to open. Why not copied into the worktree: the copy would show up in
`git status` and could be committed.

Limits: an image that no description refers to any more is not deleted; comments do not take images; the pool master
sees the text only; a draft or pull request description that quotes a task shows the `attachment:` reference, not the
picture.

## D-061 The tests after a slice and after a fix get the gate's rerun of failed tests (accepted, 2026-11-30)

Context: D-029 reruns failed tests only in the gate. The checks after a slice ran the test command once. On 30 Nov,
with four full suites running side by side, tasks 591, 592, 599, 602, 604 and 605 were parked after slice test runs
in which one to four of several thousand tests had failed; where the log names them they were different tests.

Decision: the test command of the slice checks and of the green-test step runs through the same code as the gate's
(`GateFactsCollector.RunTestsAsync`): a TRX logger into a folder outside the worktree and, when at most 10 failed
tests are named, one run of only those tests. When all pass, the check passes, the run log names them and their
output is kept next to the run (`*-test-flaky.txt`). Builds, other test commands and configured test reports are
unchanged.

Consequences: the same as D-029, a change that breaks a test only now and then can pass a slice; the gate still
builds and tests the whole change afterwards. The flaky tests themselves are not fixed by this.

## D-062 "Pause now" stops the agents, and a usage limit schedules the next start (accepted, 2026-11-30)

Context: a pause only stopped new tasks, so the pool kept working for as long as the longest task. After a usage
limit the run ended and nothing started the pool again, although the Inbox said it would start by itself; task 569
had been closed as done without that part.

Decision (owner):
- "Pause now" exists next to the pause that lets tasks finish. The running pool sees it within its poll interval and
  cancels the running tasks, the same way as Ctrl+C: agents are killed, edits committed, sessions kept (D-059). No
  retry is used. It is stored as its own pause reason, without a database migration.
- After a usage limit the pool does not wait in its process. It installs a one-off job of its own in the operating
  system's scheduler for the reset time and ends. The job is daily until it has served, guarded by the command
  itself (`--resume-limit`): it does nothing before the reset and removes itself when no limit pause is left. The
  person's own schedule is not touched.
- The UI promises a start only when that job exists.

Consequences: a start needs a signed-in user and a computer that is on; a missed one comes a day later. An older
binary does not know the "Pause now" reason and would treat it as a pause that has passed.

## D-063 A usage limit is shown as a pause, with a banner in the site header (accepted, 2026-11-30)

Context: after D-041 and D-062 a usage limit paused the pool, but the log, the Pipeline and the pool run still showed
it as failed, and nothing on every page said so (task 569).

Decision:
- A step or run the limit ended reads "Paused: usage limit, resumes at HH:mm" in amber. It is derived from the stored
  message, with no database change. A harness step and a run that reached the gate are never read this way.
- An unattended pool writes no AgentFailed, Fail or WorkFinished event for a limit; the run stays paused. The pause
  event and the report name the reason and the length ("until HH:mm, N minutes").
- The header shows a banner for account pauses (GET /api/pauses), and the Pool page's own box is left for other
  pauses. It reads the account once per pause, because that read makes a real Claude Code call. It promises a restart
  only when one is scheduled (also in the Inbox title). "Resume now" only lifts the pause. A sign-in pause has no
  countdown and waits for a person.

Consequences: a message with no reset time shows the pause's retry time while that pause is stored, else no time.

## D-064 Tests wait for states and signals, and each test host runs at most eight tests at once (accepted, 2026-12-01)

Context: under the load of several agents, full test runs failed on good branches (task 568; task 524 fixed single
tests and did not finish). The reruns of D-029 and D-061 hide this. The causes are in
`docs/knowledge/testing/why-tests-were-unstable.md`.

Decision:
- A test asserts no elapsed time and needs no sleep to pass. `tests/Shared/TestWait.cs` is the one place that waits,
  and `FakeTimeProvider` is the clock of tests; the hand-made `FakeClock` is gone. The rules are in
  `docs/TESTING.md`.
- Where "nothing happens" has to be shown, the product offers a signal. `PoolRunOptions.TriageAheadIdle` reports a
  turn of the background triage in which it started nothing. Production code does not set it.
- Tests that change PATH or environment variables run alone in their test host (`ProcessState`), and so does the
  long-input test of the secret redactor (`RunsAlone`).
- `tests/xunit.runner.json` limits each test host to eight threads. The owner approved the edits of the test
  project files and the `Microsoft.Extensions.TimeProvider.Testing` package for this task.

Consequences: the CLI test project is slower (rough figures are in that note). A wait for something that
never happens now ends after three minutes with its description. Whether the suite is stable next to other copies is
checked by a person after the merge.

## D-065 A continued task keeps its work over a conflict, and an open slice review (accepted, 2026-12-01)

Context: a retry whose merge with the base conflicted started clean, even with every slice committed. A slice counts
as done before its review, so a run stopped during that review or its fix went on to the next slice without the
findings; a usage limit during the fix undid it.

Decision:
- On a conflict an implementer run resolves it, then build and tests run. Only an unresolved conflict starts clean;
  the kept branch stays. A failed command after a resolved conflict is a finding for the next round, not a reason to
  start clean: the kept work may have been unfinished. A limit or a lost sign-in ends the attempt and drops nothing.
- The checkpoint holds the open slice review. Without an answer the slice is reviewed again; findings go to the next
  slice, and into `REJECTED.md` when that slice is rejected. A limit during the fix keeps the edits and ends the run.

Consequences: a retry after a conflict can cost one agent run and one build and test before it fails over to a clean
start. A fix that ran and did not pass the checks is still undone; the final review reads the whole change.

## D-066 The sign-in, the account check and the agent runs read the same Claude Code sign-in (accepted, 2026-12-01)

Context: on 1 Dec 2026 a colleague on a Mac signed in from Settings and still got "Not logged in" from triage; the
account block said "not signed in". "Sign in again" opens a Terminal, which has everything the shell profile sets.
The check and the agent runs start `claude` with an allow-list environment that dropped `CLAUDE_CONFIG_DIR`,
`CLAUDE_SECURESTORAGE_CONFIG_DIR`, `USER` and `LOGNAME`. In Claude Code the config folder variables move the stored
sign-in (on macOS they change the name of the keychain entry). The report does not show which of this happened there.

Decision:
- Every `claude` process also gets those four variables (`ClaudeEnvironment.AccountVariables`). None holds a
  secret. Build and test commands do not get them.
- On macOS the Terminal command sets or clears the two config folder variables as Autopilot has them, so a shell
  profile cannot send the sign-in elsewhere. A folder set only in a shell profile is not used: Autopilot must be
  started with the variable. On Windows and Linux the sign-in already inherits the environment of the site.
- The real call of the account check has `--setting-sources ""`, like an agent run.
- The account block names the program the agents start, their config folder and, while not signed in, the sign-in
  command for exactly these. A sign-in error of an agent run ends with the same facts. `GET /api/claude/account`
  has the new fields `executable`, `configFolder`, `configFolderVariable` and `signInCommand`.

Passing the whole environment to `claude` was rejected: it would give agent shells the person's tokens and switch
runs to API billing.

Consequences: a person who set `CLAUDE_CONFIG_DIR` where Autopilot runs now has the agents on that folder instead
of `~/.claude`. A sign-in that exists only through a user settings file now shows as not signed in, as the agent
runs already saw it. The running pool and the site get this only after a restart with this build. The Mac behaviour
is covered by tests of the commands and the environment; it was not run on a Mac.

## D-067 Autopilot mode works off more parked tasks, and every attempt it adds can be undone (accepted, 2026-12-01)

Context: on 1 Dec 2026 the Inbox held parks nobody had to decide. The re-check of parked tasks (task 583) put a
task back only when a task it waited for had merged, or once after an infrastructure error. One task failed on a
test that a later commit of the base had fixed. Others needed files outside the writable paths (`AGENTS.md`,
`DECISIONS.md`, `CONTRIBUTING.md`), where no number of attempts could pass. One was already done and could only
wait. Undo of a put-back also added the task to the pool again, instead of parking it. The owner approved the
four parts below.

Decision, all of it only in Autopilot mode:

- **One extra attempt.** A task with used-up retries gets at most one attempt the pool adds, until a person puts it
  back (`pool unpark`, **Retry**, or an answer on the Inbox). The failure count stays at `onFailure.retries`, so
  one more failure parks it. The pool looks at a new park at once, and at a given park only once.
- **Facts come from code.** `ParkEvidenceCollector` reads the run folder and git: the tests that failed also when
  run alone, whether the task changed their files, newer commits of the base on those files, other runs in which
  they were flaky, the reviewer's findings, and whether the gate said high risk. A high-risk change stays with a
  person.
- **The master suggests, code decides.** The master answers `base-fixed`, `unstable`, `real` or `person`.
  `ParkReviewGuard` gives the attempt only when the facts agree. `base-fixed`: no failed test is the task's own,
  each has a newer commit, and the master names one of them. `unstable`: no failed test is the task's own, and
  each was flaky in another run. `real`: there are notes that cite a failed test or a finding. Anything else
  stays, with one line that says why.
- **Blocked files need no model.** A file is blocked when the agents cannot write it now, the last implementer
  answer names it, and the hook refused it or the review points to it; a refused delete counts when no delete
  command is allowed. The park reason says so first. Autopilot never widens its own rights. When a person allows
  the write, the task gets its one attempt.
- **Already done is verified, not closed.** Triage has a new field `alreadyDone`. Such a task is not put to the
  master as a question. The master names a file, a line and a test for each acceptance criterion; code checks
  that they exist and runs the named tests in a detached checkout of the base. The Inbox shows the result with
  **Close task** and **Not done, build it**. Only a person closes.
- **Undo restores the park.** Undo of a put-back takes the task out of the pool, restores its reason, category and
  failure count, removes the master's note, and holds the task until a person puts it back. A running task is not
  touched: pause the pool first. The CLI and the site use the same code.

Parks with a `stayHuman` or always-ask category, a secret value in the text, a master that did not decide, or a
suspected defect in Autopilot are not reviewed. The merge gate is unchanged. Each master run counts against the
budget and the decision limit.

Rejected: retrying every used-up task once without reading the failure (it repeats real failures at full cost), and
letting the master close a done task (a wrong close is hard to notice).

Consequences: the tables `pool_park_reviews` and `pool_put_back_undo` are created by the pool state store (D-030).
A new used-up park costs up to one master run, and an already-done check also one test run. "Already done" parks of
older builds are recognised by their text and triaged once more to get criteria. Verification needs a
`dotnet test` command; with another one the criteria stay unproven. The close button exists only for local tasks.

## D-068 The lists beside the panel are 340px wide, titles take 2 lines, a group shows progress (accepted, 2026-12-02)

Context: with a task open, the Pipeline list was 340px and the Tasks list 459px (`minmax(380px, 1fr) minmax(0, 2fr)`,
D-053). Both cut a title to one line, the Pipeline list had no `Last` column and an empty gap before `#id`, and a group
row on the Tasks page showed the count of open tasks, which says little. The owner asked for one width and the mockup
`docs/design/list-width-mockup.html` was approved.

Decision:

- **One width.** `.tasks-layout.has-detail` is `340px minmax(0, 1fr)`, as the Pipeline list.
- **2-line titles.** `.tt-ttl` of the shared tree row is clamped to 2 lines; the row grows (`height: auto`, at least
  `--h-control`).
- **Pipeline list.** Each item shows the `Last` age before the ring, the head says `Work item` and `Last`, and the
  chevron gap of the shared row is dropped for tasks (`noGap`).
- **Group progress.** A group row shows a bar, closed tasks out of all its tasks (`progressEl`), in place of the count
  of open tasks.

Consequences: `treeTaskRow` takes `last` and `noGap`; `openCountEl` is replaced by `progressEl`. A list row is taller
than one line when the title wraps, so the row height is no longer fixed beside the panel.

## D-069 The System diff tab shows a raw diff with a scope selector, also without an explainer page (accepted, 2026-12-02)

Context: D-056 dropped the raw diff of a run in favour of the System diff tab and the branch. The tab only existed when an
explainer page had been generated, and no code generates one yet, so a reviewer could not see what a task changed, nor
what each step (red test, fix, review fixes) changed on its own (task #215). The owner chose to show it in the tab.

Decision: this replaces the part of D-056 that dropped the raw diff.

- The System diff tab is shown for every task with a run. It opens with the raw diff of the task branch, read from the
  repository by `GET /runs/<id>/diff?scope=<scope>` (base commit from `base.txt` against the branch head).
- Scopes: **Whole branch** (always), **Red Test**, **Implement/Fix** and **Self-review**. Self-review means the commits
  that fix review findings (gate review rounds and slice reviews); it is not a runnable step.
- The pipeline records the commit of each of those steps in `diff-scopes.json` in the run folder (`DiffScopes`). A step
  scope is the diff of each recorded commit against its parent. A scope with no commits is not offered; a commit that is no
  longer on the branch is ignored. The diff is cut at the same limit as the gate report diff.
- When an explainer page exists, its frame and "Open in a new tab" link stay below the raw diff, as before. The panel still
  opens on System diff while the draft waits at Merge only when a page exists.

Consequences: runs made before this change have the Whole branch scope only.

## D-070 One more agent starts only while the machine has room (accepted, 2026-12-02)

Context: with `pool.concurrency` above 1 the pool started agents as soon as a slot was free, however busy the machine
was. A loaded machine made every agent slower and could push builds and tests into timeouts, which looked like task
failures. Task 88 asked for the start to depend on free CPU and memory and for the task to stay queued instead of
failing. The owner chose a setting with conservative defaults; measuring one agent over three runs to tune them is
left for later.

Decision:

- **Setting.** `pool.resources.maxCpuPercent` (default 75) and `pool.resources.maxMemoryPercent` (default 80), 1 to 100;
  100 turns a check off.
- **Gate.** `PoolRunner` asks `IMachineLoad` before it starts a task while at least one agent already runs. Over a
  limit the task keeps waiting with the reason "machine busy: CPU is over N%" (or memory) and is looked at again at the
  next pool poll. It is not parked and not marked blocked.
- **First agent.** With nothing running the task always starts, otherwise a busy machine would leave the pool idle and
  the "nothing can start" check would park the queue.
- **Reader.** `SystemMachineLoad` reads Windows (`GetSystemTimes`, `GlobalMemoryStatusEx`), Linux (`/proc/stat`,
  `/proc/meminfo`) and macOS (`sysctl`, `vm_stat`; CPU is the one-minute load average per core). A reading that fails
  or is not yet available is null and never holds a task back.

Consequences: the reason text names the limit, not the reading, so the slot detail does not change at every look. The
default limits are guesses until measured. A task queued behind the gate is not shown anywhere but its slot detail.

## D-071 A task can store a goal check that Autopilot runs itself, within caps (accepted, 2026-12-02)

Context: task 219 asks that the implementer keeps working until a stated command passes. The risks are a loop without an
end and a model that says "done" when it is not. Running a stored command is also a security question. The owner chose to
settle the design first and then build the first slice.

Decision:

- **Stored per task, set by a person.** The command and its caps are a row in the workspace table `task_goal_checks`
  (`GoalCheckStore`, created by the store itself like D-030). It is not read from the task text, because the pool master
  and the spec step edit that text. The row is written only by `autopilot task check set <id> "<command>"` (and cleared by
  `task check clear`). A history line names who set it. The site does not write it yet.
- **Autopilot runs it, the exit code decides.** The new pipeline step `goal-check` runs after the implementer (Simple
  pipeline: in the Implement stage; Full: after green-test) and before the review. It uses the same shell path as the
  build and test commands (`RunCommandAsync`: the child gets the allow-listed environment, in the task's worktree). Exit
  code 0 passes. The implementer's own claims are never read. A task without a stored check passes through the step.
- **The command policy is the agents' shell policy.** `GoalCheckPolicy` runs the command through
  `ToolPolicyEvaluator` as a Bash call of the implementer role: a configured project command exactly as written, or a
  command of the role's allowed list, with no chaining, redirection, substitution, variables or quotes and none of the
  forbidden argument prefixes. It is checked when a person sets the command and again before every run. A command that
  fails the check is not run and the run is rejected. Autopilot never writes a goal check and an agent cannot.
- **Caps are mandatory and conservative.** Rounds: 3 checks by default, at most 6 (a fix round runs between two checks).
  Minutes: 30 for the whole loop, at most 120; a command still running at the deadline is stopped and counts as failed.
  Spend: 5 USD for the fix rounds by default, at most 20; it is the API-price equivalent the agent CLI reports
  (`CostUsd`) and is checked before each fix round, so a run can pass the cap by at most one round. A task may lower a cap
  or raise it up to the ceiling, never past it. The loop also stops when a fix round changes nothing.
- **Each round is recorded and shown.** Each check is a stored step with role `goal-check` and its round (the same
  `agent_runs` rows as every step), with the outcome `passed`, `capped` or `no-change`. The pipeline page and the log show
  it as "Goal check N" in the Implement stage; a failed round shows its reason. The output of each check is kept in the run
  folder as `goal-check-round-N.txt`.
- **A stop is a rejection.** At a cap, or after a fix round that changed nothing, the run is rejected with the finding
  `goalcheck.failed` that names the cap. The merge gate still runs after a pass: the goal check adds a condition and never
  replaces one.

Rejected: reading the command from the task text (an agent can change it), letting the agent choose or run the command and
report the result (the model would declare success), and no cap on spend (a loop that costs without an end).

Consequences: the next slices are the site (a field on the task page that shows and sets the check and a round list) and
spend for the whole run instead of the fix rounds only. The pipeline definitions have a new step id, so a custom
definition without it never runs a goal check.

## D-072 Each kind of failure has its own retry policy, in a table in the pool config (accepted, 2026-12-02)

Context: task 222. The pool had one number, `pool.onFailure.retries`, for every failure of an agent run, and one wait,
`pool.onFailure.pauseMinutes`. A network error, a usage limit, a failed test, a failed goal check (D-071) and a timeout
fail for different reasons and cost differently to try again. Resuming already works: a retry goes through
`PrepareRetryAsync`, which keeps the attempt's branch and `RunCheckpoint`, so a retried step continues from there
(`pool.retry.continue`).

Decision:

- **A table by failure kind.** `pool.onFailure.steps` holds rows named by `StepFailureKind` in camel case: `network`,
  `usageLimit`, `testFailure`, `goalCheck`, `agentFailure`, `mergeConflict`, `timeout`. A row sets `retries` (0 to 3) for
  the kinds that run again and `waitMinutes` (at least 1) for the kinds that pause the pool. A field that is not set keeps
  the default of its kind.
- **Defaults are conservative and change nothing today.** Without a row a kind uses `onFailure.retries` (1) and
  `onFailure.pauseMinutes` (30). The one exception is `goalCheck`, whose default is 0: the goal check already loops inside
  the run within its own caps, so a retry would pay for the same loop again. A reset time that is known still wins over
  `waitMinutes`.
- **One counter.** The failures counted for a task (D-037) stay one number; each failure compares it with the retries of
  its own kind. A timeout counts `timeout.retries` free continuations first, then is an `agentFailure`. A merge conflict
  counts `mergeConflict.retries`, the first conflict still free.
- **The kind comes from the result.** `StepFailures.Classify` reads the run's message and the gate findings
  (`goalcheck.failed`, `tests.build`, `tests.pass`, `greentest.failed`, `slice.failed`); the pool master still decides
  whether a failure is the task's own, infrastructure or an Autopilot defect.
- **Replaced:** the single use of `onFailure.retries` and `onFailure.pauseMinutes` in the pool runner. The two keys stay as
  the base numbers of the table, so no config file breaks.

Out of scope, left for follow-up tasks: a "restart from step" action in the web UI and the CLI, and a new run state machine.

Rejected: a separate retry path next to the old one, and a counter per kind (more state for the same behaviour).

## D-073 Scheduled prompts run as headless agents in the repository folder, one OS job each; the Claude app tasks are imported once and start off (accepted, 2026-12-01)

Context: a work project runs seven prompts on a timer as Claude app scheduled tasks (exception watches, daily
status, weekly chat signal, nightly docs and test cleanup, weekly review). The old Autopilot showed them on
its Automations tab from a daily export; Dev Autopilot had no place for them. The owner wants Dev Autopilot to run
them, and expects to need timed prompts in every project (task 585).

Decision:
- An automation is a prompt with a trigger: a schedule, a single date or an event of the project. Automations and
  their runs are per project in the workspace database, in tables their store creates (D-030).
- Dev Autopilot runs them itself. A timed one that is on has its own OS scheduler job (Windows Task Scheduler or
  crontab, through `IScheduler`) named `Autopilot <project> schedule <id>`. An event one has no job: the UI process
  and `schedule tick` check the events, and each event fires an automation once.
- A run is one headless Claude Code run in the project's repository folder: no worktree, no gate, no merge and no PR
  of its own. The stored prompt is not changed; an event's facts, or why and next step, are put above it. The path
  guard allows the repository folder and the extra folders of the automation, `--permission-mode dontAsk` stays, and
  a run stops at its time limit.
- The Claude app tasks are copied once, not synced: the prompt is edited in Dev Autopilot afterwards. An imported
  automation starts off, so nothing runs twice. A person turns the Claude app task off and then turns this one on;
  Autopilot never edits or turns off a Claude app task.

Rejected:
- Showing the Claude app's tasks on the tab: the Claude app keeps its schedule to itself, so the old site needed a
  daily export. The list would be only as fresh as that export, and Dev Autopilot could not run or change a task.
- Running them in a worktree with the gate: these prompts do not change code, and they must see the repository as it
  is.

Consequences: a run works in the folder the person works in, and nothing checks or merges what it writes. A run needs
this computer and its Claude Code sign-in. The import needs the repository's
`.claude/autopilot-runs/automations.json`, which only that project has.

## D-074 The pull request watcher only reports and asks, and it has hard stop rules (superseded by ADR 0200 for the integration pull request, 2026-12-16)

Context: task 212. After a pull request opens, Autopilot should follow replies, votes and checks, but never loop for ever and
never let text from a pull request drive an agent that pushes. The owner chose option A on the task: report only.

Decision:

- **Report only.** `PrWatcher` (`Autopilot.Core/PullRequests`) reads a pull request through `IPrTracker` and tells a person
  through the same interface. The interface has two methods, `GetSnapshotAsync` and `NotifyAsync`; it offers no push, no
  ready-marking and no merge, so the watcher cannot do them. A test pins the method list. The notice never goes in as a
  comment under the pull request, or the watcher would read its own notice.
- **What it sees.** New comments (asks a person), changed votes (asks only for a negative vote), failed check runs (asks).
  Comments and votes that exist at the first read are the baseline and are not reported; a failed check is.
- **Stop rules, all finite.** `PrWatchLimits`, in the style of D-071 with a default and a ceiling: 200 polls (ceiling 1000),
  2880 minutes (ceiling 10080), 5 USD spent under the pull request (ceiling 20), a poll every 60 seconds (at least 10).
  The failed check runs the watch reports are the first failure plus `pool.onFailure.steps.testFailure.retries` (D-072), at
  most 4; there is no second retry table. When a limit is hit the watcher asks a person once, stops and reads no more.
  A merged or abandoned pull request ends the watch.
- **Cost** is read from `IPrWatchSpend`; the watcher spends nothing itself, the number is what agents spent under the pull
  request.

Not built, left for follow-up tasks: the Azure DevOps implementation of `IPrTracker` (threads exist in the client; votes and
policy evaluations do not), a caller in the pool, and settings for the limits in the config file. Task 64 (re-read the pull
request before `Resolved` and merge mode) stays open until merge mode is decided.

Rejected: fix rounds that push to the agent branch (untrusted text would drive a pushing agent), and a retry counter of the
watcher's own.

Superseded for the integration pull request by [ADR 0200](docs/adr/0200-the-integration-pull-request-can-start-fix-rounds-from-allow-listed-review-comments-and-red-checks.md): fix rounds from allow-listed review comments and red checks, off by default, with guards. The watcher itself stays report only.

## D-075 An agent runner declares what it can do, and a caller checks the flag (accepted, 2026-12-03)

Context: `IAgentRunner` had one method and `ClaudeCodeRunner` is its only implementation. Callers assumed what Claude
Code does (a stored session can be resumed, tokens are reported, the tool list is enforced). A second runner could not
say which of these it lacks (task 220).

Decision:
- `IAgentRunner` gets `AgentCapabilities Capabilities` (flags: Streaming, Resume, ReportsTokens, EnforcesToolAllowList,
  ReadOnlyRun). The default is `None`, so a runner states each capability it really has; the same interface is evolved,
  there is no second one.
- `ClaudeCodeRunner` declares Resume, ReportsTokens, EnforcesToolAllowList and ReadOnlyRun, and each has a test that
  shows the behaviour behind it. It does not declare Streaming: it starts `claude -p --output-format json` and gets one
  result when the process ends.
- A caller checks the flag. The pipeline starts a resumable session only when the runner has Resume, even when
  `pool.retry.resumeSession` is on.
- Replay fixtures: a recorded output is a file under `tests/Autopilot.ClaudeCode.Tests/Fixtures`, listed with its
  expected result in `Fixtures/replay/replays.json`, and replayed through `ClaudeResultParser`. The recordings are the
  existing real Claude Code 2.1.332 outputs; the stream-json transcript is hand-written and says so.

Rejected: a second provider before the interface had proved itself; a capability that a wrapper imitates (a runner that
cannot resume does not get a fake session); a new interface next to `IAgentRunner`.

Consequences: a new runner starts with no capabilities and gains each by implementing and testing it. Other callers
(token budgets, the read-only roles) can check their flag the same way when a second runner exists. Real streaming is
open: it needs a runner that reads `--output-format stream-json`.

## D-076 A project can define releases; a selector filters the lists and a run of one task builds on its release's branch (accepted, 2026-12-03)

Context: task 198. Work in one project often belongs to more than one release (a current one and the next), each with its
own branch. Until now a project had one `baseBranch`, and every list showed every task.

The old tool's selector was read at the previous site, read-only: one drop-down in the page header with each release found
on the work items, the current one marked, "All releases" last; it filters the Pipeline page only, and the choice lasts
until the page is reloaded. What is built here follows the task text and widens that (four pages, remembered per
project); it is not a copy and is not claimed to match.

Decision:

- **Releases are defined by hand** in the project settings: `releases.items` (name, branch, optional tracker iteration,
  optional start and end date, state `current`, `upcoming` or `shipped`; at most one is current) and
  `releases.defaultForNewTasks`. Branch patterns and reading releases from the tracker are not built yet.
- **A task has a release** by a `release:<name>` label (set by hand, or the default for a new local task), or else by its
  tracker iteration matching the release's `iteration` (whole path or last segment). The label wins. A task that matches
  none has no release.
- **The selector** sits at the end of the tab row and only exists when the project has releases. It offers each release
  with its open tasks, "No release" when some tasks have none, and "All releases". The default is the current release.
  The choice is kept per project in the browser, so it survives a restart. Tasks, Pipeline, Inbox (list and badge) and the
  Pool queue ask the server with `?release=`, so the counters follow the choice. Choosing only re-reads the page: it never
  starts or changes a run.
- **A run of one task** (`implement`) builds on the branch of the task's release, and its draft pull request targets it.
  A task without a release keeps today's base branch.

Left for the next slice: pool runs per release with `integration/<release>` and the final pull request to the release
branch (option A of the answer on the task: one release per run, fixed at start). The tool still never opens or merges
a pull request into a release's main branch.

Consequences: a project without `releases` behaves exactly as before and sends the same requests.

Slice 2 (same task), also decided here:

- **Settings has a Releases section** with its own Save button (`PUT /releases`, which runs the same checks as the
  settings file; nothing is written when one fails). It lists the releases, their iteration, dates and state, and the
  release new tasks get.
- **A wrong target is only flagged.** The run's recorded base branch is compared with the branch of the task's own
  release; a difference shows as a red "Target" line in the run's gate report. A task without a release is not judged.
  Nothing is changed or blocked.
- **Counts follow the release.** The Pool task list and its counts take `?release=`; a finished task that is no longer
  open has no readable release and shows under "All releases" only. The project switcher counts (Inbox and running)
  use each project's remembered choice, or the current release when none was made.

## D-077 A secret goes only to its own host, checked in code (accepted, 2026-12-03)

Context: task 28. A person listed each secret and the one host it may reach and confirmed the agent may build the checks. Same record as ADR 0032; the table is `docs/SECRETS.md`.

Decision:

- **One check in code.** `OutboundHostGuard` compares the host of the target address with the allowed host before the request is built (https only, loopback http for local fakes). A mismatch is refused and nothing is sent.
- **Redirects are never followed.** Clients that send a secret have automatic redirects off, a 3xx answer is an error, git runs with `http.followRedirects=false`.
- **Hosts.** Azure DevOps token and git header: the `organizationUrl` host. Service principal client secret: `login.microsoftonline.com` only (no sovereign clouds, not configurable). GitHub token: `api.github.com` or the host of the `HttpClient` base address. Webhook address: its own configured host.
- **One refusal test per secret** (another host refused, nothing sent; redirect not followed).

Consequences: a new secret needs a code check, a test and a row in the table. A secret found going to a host that is not in the table is reported, not allowed. The GitHub connector takes its `HttpClient` from the caller, who must build it with `NoRedirectHandler()`; nothing builds the connector yet.

## D-078 Task events go to another system through a command hook and an outbox (accepted, 2026-12-03)

Context: task 588, the outbound half of the sync with a team's own task system (task 587 is the inbound half). Record: docs/adr/0033.

Decision:

- `sync.onChange` (`command`, `events`) per project, off by default. Only a task with an external id and a listed event runs the command, with the event as JSON on stdin and a 10 second timeout.
- The command's environment is `ChildEnvironment` plus the project's `passEnvironment`, nothing else.
- Every event is written to a persistent outbox first; an idempotency key (also in the payload) stops a second delivery, also after a restart.
- A failed delivery is retried after 5 s, 30 s, 2 min and 10 min beside the pool; the pool never waits for it. One warning and one Inbox entry for the project while it fails.
- `autopilot sync log` and the Settings page show the last deliveries. docs/SYNC.md has the payload, an example script and the security notes (the command is trusted config, set only by the owner).

Consequences: delivery is at least once, so the receiving script must use the key.

## D-079 A slice with nothing left to do is done, not failed (accepted, 2026-12-03)

Context: on 3 Dec 2026 three pool tasks were parked with "the implementer made no changes" twice, with no failing test
and no review finding. The goal of the slice was already met by earlier slices, but a slice without a change counted as a
failed attempt, the retries were used up and the task waited for a person (task 693).

Decision:
- The implementer's schema has an optional `alreadyDone` object: a `reason` and `evidence`, a list of `file` and `line`
  (with a short `text`). It is advice: `OutputParser.TryParseAlreadyDone` reads it, and an answer without a reason or
  without one complete evidence entry is no claim.
- Code decides. A slice that produces no commit goes on only when there is a claim, every evidence file exists inside the
  worktree (never in `.git`) with the named line, and the slice's build and tests, which run before the commit, passed.
  The slice is then marked done by an empty commit with the usual slice marker and the evidence in its body. The run
  log and the task history say "done without changes". The last slice goes on to the reviewer and the gate as any other.
- Everything else keeps today's behaviour: the slice fails, the pool retries, then parks. The park reason now ends with
  the implementer's own reason (its claim, else its summary and doubts, 400 characters at most). A claim followed by a
  failing build or test keeps the one extra round and shows the claim in the stop reason.
- A retry on a kept branch whose earlier attempt already holds the slice (D-069) is unchanged.

Rejected: counting a slice done on the claim alone; running a second agent to ask whether the goal is met; a new slice
state on the Pool page (the marker commit and the log are the record).

Consequences: one more optional field in the implementer's answer, which older runs and recorded answers do not have.

## D-080 A gate command that times out is an infrastructure stop, not a task failure (accepted, 2026-12-03)

Context: task 694. Tasks 679 and 685 were parked for "tests failed" and "test count dropped" after the head test run hit the fixed 30 minute timeout under four busy slots. Same record as ADR 0034.

Decision:

- **No verdict from a timeout.** A setup, build or test command that runs out of its time throws `GateTimedOutException`: no `tests.pass`, `tests.build` or `tests.count` finding, partial result files are not read, the run is not cached as a base result.
- **Pool treatment.** `InfrastructureErrors` recognises the text "The gate timed out after N minutes ...": the task stays queued, no retry is used, the pool pauses like for a network error.
- **Configurable.** `gate.commandTimeoutMinutes`, default 30, 1 to 1440, refused outside that range like `roles.<role>.timeoutMinutes`.

Consequences: a real hang is retried after the pause instead of rejected after two tries. Doctor keeps its own fixed build time.

## D-081 Line comments on a diff are mirrored to Azure DevOps and start a rework only after a confirm (accepted, 2026-12-03)

Context: task 213. A person points at lines of a run's diff and the agent reworks exactly that. The owner chose Azure
DevOps only, and a run only after a confirm click. Full record: ADR 0035.

Decision:

- **The diff lines are drawn by the app**, in a "Changed lines" section under the explainer frame of the System diff
  tab (the frame is sandboxed and cannot host an editor). GET /runs/{id}/diff-lines parses the run's branch against
  the run's base commit (the base branch when the run has none); a branch that cannot be read is an error with a reason, never an empty list.
- **Comments** (task, run, file, side, line, text, author, time) are kept in the project's data folder. Edit and delete
  work until the comment is sent into a rework run; then it is read-only with the run number.
- **The mirror is Azure DevOps only** and writes one pull request thread per comment, idempotent by the comment id. An
  edit is not posted again; a delete removes only the local copy. A failure keeps the comment as "Not sent to PR" with
  the reason and "Send again". Other trackers and runs without a pull request stay local, and the section says so.
- **A rework starts only from the confirm dialog** (POST /tasks/{id}/rework with confirm and the listed comment
  ids): one run of the same task on its existing branch (implement --rework-file), the comments as the instruction,
  each prefixed with ile:line. The server refuses with 409 while a run of the task is active or when a listed comment
  is already locked. Comment text is data for the agent, never a command.

Consequences: a person should check that posting comment text to the pull request is acceptable for their
organisation, and that threads do not follow edits or deletes. The run number shown on a locked comment is the id of
the job that took it.

## D-082 Research proposals stay in the feature's group (accepted, 2026-12-04)

Context: a research task created its proposals as tasks without a parent, so a feature split into tasks by research
could not be seen or run as one group; a person had to find the proposals one by one.

Decision: `PipelinePoolResearch` creates each proposal as a child task: in the research task's group when it has one,
under the research task itself when it has none. The proposals still get the label `proposal` and nothing puts them
in the pool.

Consequences: a feature is one group page (description, research task, proposals) with one "Run pool for this group".
A group run adds only leaf tasks: a research task without a group becomes the group, so the run takes only its
proposals; a research task inside a group is a leaf, so a person closes it before the group run, or it runs again.

## D-083 One task panel at the top, and a group is found and opened like a task (accepted, 2026-12-04)

Context: D-045 opened the panel level with the view. On the Tasks page the list changes shape when a task opens, so
the panel landed in the middle of the page. A group opened in its own panel without the Pipeline and System diff
tabs, and the Tasks search counted a group found by its number but drew no row for it.

Decision: the panel always shows at the top of its column; when that top is above the screen the page scrolls up to
it (`revealPanel` in `pipeline.js`). Tasks and Pipeline open the same tabbed panel for a task and for a group; only
the first tab differs. The Task tab of a group is the group view (its tasks and buttons, `renderTaskTab` in
`tasks.js`). A search that matches a group shows the group row with all its tasks. Only the search does: a chip
(State Open, say) never keeps a whole group, so an open group shows only its tasks that pass the chips (`keptIds`).

Consequences: picking a task far down a long list scrolls the page up to the panel, so the clicked row leaves the
screen; the row stays marked and Close returns to the list. D-045 is superseded; `overflow-anchor: none` stays.

## D-084 A research proposal carries its own acceptance tests (accepted, 2026-12-04)

Context: the research agent wrote the acceptance tests of each proposal only in the report (`research/<n>.md` in the
workspace, outside the repository) and the proposal task said "Acceptance tests are under task A in the report".
Triage and the pool master read the task and the repository, never the report, so they had no contract: task 724 was
parked for a person, and the pool master answered the other three by making up tests of its own.

Decision: each proposal in the research answer has `acceptanceTests` (required in the schema), and the prompt says a
proposal never refers to the report or to another proposal. `PipelinePoolResearch` writes them into the task as its
`## Acceptance tests` section (`AcceptanceTestsSection.Render`).

Consequences: a proposal from research is a task triage can mark agent-ready on its own. The report still lists the
tests for a person who reads it; the task is the copy the agents work from.

## D-085 Research reads the pool's integration branch in its own worktree (accepted, 2026-12-04)

Context: the research agent ran in the project folder. It read untracked files there (drafts under `docs/knowledge/`
that were never committed), and proposal 738 named them as files to change. The implementer works on the integration
branch, where those files do not exist, so the task would park for a person.

Decision: in a pool run `ResearchRunner` resolves the integration branch and runs the agent in a detached worktree of it
(`@research-<id>` under the worktree root), removed after the run, the same way the pool master reads the branch
(`PoolMaster`, `@master-`). Without git or a branch it keeps the project folder.

Consequences: research sees exactly what the implementer will see. Work that exists only in the project folder is
invisible to it until it is committed.

## D-086 The task description shows the Spec mockup in a sandboxed frame (accepted, 2026-12-05)

Context: the Spec step writes `### Mockup` with a link to `docs/design/task-<id>-mockup.html`. The link is relative, so
the description showed it as plain text, and a person had to find the file on a branch to see the mockup.

Decision: `GET /api/projects/{key}/tasks/{id}/mockup` reads that file from git (`TaskMockups`): the task's newest run
branches first, then the pool's integration branch, then the base branch. It is served with a policy that allows no
scripts and no requests (`default-src 'none'`, `sandbox`, `frame-ancestors 'self'`). In the description, a link whose
target is exactly that path becomes a frame with `sandbox` (no `allow-same-origin`, no `allow-scripts`) plus a link
that opens the page in a new tab. Other relative links stay text.

Consequences: a mockup that needs JavaScript or loads pictures from the network shows without them. The Spec agent
already draws static pages with inline styles, so nothing changes for it.

## D-087 A panel shows the next step, not every action (accepted, 2026-12-05)

Context: the task panel showed every action at once (Start now and Add to pool as links, Edit, Triage, Close task on
the Task tab, Edit task and Triage again in the head, Implement now and Add to the pool in the Pipeline banner), in
four looks and under two names for the same action, with nothing saying which one to press. The group panel had four
equal buttons with its main one, Run pool for this group, last.

Decision: one next-step bar under the title, the same on every tab: the state in a sentence, one primary button for
the next step, a second only when there are two real choices, the rest under a ⋯ menu in a fixed order. Edit becomes a
pencil next to the text it edits. The group panel shows its progress and "Run N ready". All panel buttons use the
`.bt` system. The rules and the table per state are in `docs/knowledge/ui/panel-actions.md`; the drawing is
`docs/design/panel-actions-mockup.html`.

Consequences: Re-triage and Close take two clicks except when they are the next step. The panels show three new
facts: the place in the pool queue, how long a running step runs, and a group's progress.

## D-088 The Automations page uses the shared base (accepted, 2026-12-05)

Context: the Automations tab (task 585, D-073) was drawn before the shared base settled. It had its own header, a table
with small faint column titles, the old `primary` / `sm` / `danger` buttons, its own panel head, an empty state outside
any panel, and a stray "null" text under the header when there was nothing to import (the page called the browser's
`append` with a missing banner). It did not look like Tasks, Pipeline, Pool or Inbox.

Decision: visuals only, the same fields and data. The header is the Pool page's (h1, state chips, the scheduler hint, the
live indicator and New schedule on the right). The list is a `.panel` with the `.sort-head` column row. Every button is
from the `.bt` system: one primary per view (Save or Create in the panel, New schedule in the empty state), Delete is
`.bt.dz`, the days are a `.bt-seg`, the MCP servers are `.bt` toggles. The side panel is the Pipeline's (`.rp`,
`.rp-head`, `.xbtn`, `h4.sec` for Runs). The empty state sits in a panel with the templates as `.bt` buttons. Parts that
may be missing go through `put`. Drawing: `docs/design/automations-look-mockup.html`.

Rejected: a button style of the page's own; it would make the page differ from the others again.

Consequences: `AutomationsPageTests` fail when a button leaves the `.bt` system or a second primary appears. The
automations proposed with this change (close merged tasks, pool run report, stale task triage, GitHub intake) are tasks
763-766; they need task 762 first, because a scheduled run cannot call the Autopilot CLI today.

## D-089 The tab icon is the brand ring with the gate dot (accepted, 2026-12-05)

Context: the tab icon was a blue square with a white "A", unlike the blue ring the header shows as the brand. The owner
picked one of five drawn options (the ring, the ring with a gate dot, the step dots, a heading dial, the gate dot with
an Inbox badge).

Decision: `favicon.svg` is the header's ring with a green dot inside: work that passed the gate. It uses the token
colours, with the dark ones under `prefers-color-scheme: dark`, so it reads at 16 px on light and dark browser tabs.

Rejected: the step dots and the heading dial (they blur at 16 px), and a red Inbox badge on the icon (a new behaviour;
the Inbox tab already shows the count).

Consequences: the icon follows the system theme, not the site's own theme switch. `LookBaseTests` checks its colours
against the tokens.

## D-090 The Automations form shows the fields of its trigger (accepted, 2026-12-05)

Context: the form of task 585 built a Trigger select, the event fields and Why and Next step, but never put them on the
panel, and its selects called a `sync()` that did not exist. Changing Repeats threw, the days of the week never showed,
and an automation that runs once or on an event could be made only with the CLI. The server already took every field.

Decision: the form shows Trigger under Name and only the fields of the picked trigger. A schedule: Repeats and At, and
Days for "days of the week". Once: Date, At, Why and Next step. On an event: the event, and the label for "a task gets a
label". The save sends what the trigger needs: repeat `none` and the date for once, the event kind (an empty one turns an
event trigger off) and its label for an event, why and next step only for once. A group of buttons (Days, MCP servers)
sits in a `div.f`, not a label, because a click on a label's text presses its first button.

Consequences: `AutomationsPageTests` checks which fields each trigger shows and what each save sends.

## D-091 A confirm dialog opens on its default button (accepted, 2026-12-05)

Context: `ask` in `dom.js` left the first focus to `showModal`, which puts it on the first field of the body. In the
Run pool dialog that is the optional "Most tasks" field: it lit up with a focus ring as if it had to be filled in,
while the usual answer is to leave it empty and confirm.

Decision: `ask` moves the focus to its confirm button after `showModal`, so Enter confirms with the defaults. A
`danger` dialog starts on Cancel instead, so Enter never deletes or stops something by accident.

Consequences: every confirm dialog behaves the same; a field in a dialog body gets the focus only when the person
clicks or tabs to it.

## D-092 The Knowledge page opens on what waits for a person (accepted, 2026-12-05)

Context: the Knowledge page was the last page on the old look. Its column head held the title, the count and three
buttons in 340px, so "Knowledge" broke into letters; the right pane showed every proposal with its full diff at once,
named by its path and a kind such as "ChangeEntry"; the pending pull request listed its files above the list; tag chips
cut the titles; the reader printed Markdown tables as raw pipes; and the paid repository analysis sat under 57 rows.

Decision: the page asks what a person comes for. Reviewing what agents propose is the one job that waits on someone, so
the page opens on it: a "Proposals to review" row at the top of the list and a queue on the right with one next-step bar
per proposal (the D-087 style): Change "entry title", New entry "title", Needs a rewrite or Out of date (the server
found the diff no longer fits the file, so only Reject is offered), the reason, the source tasks, Reject and Accept;
Accept shows "Saving to the pull request…" at once, because the commit and push take many seconds; only the first is open, a long diff shows 14 lines and "Show all", and after a decision the next one
opens. A bar above the columns holds the counts (entries, proposals that wait, changes pending in the pull request, its
files behind a toggle) and the page actions (New entry the one primary, Add skill, Analyze the repository as a text
button, hidden when the build has no analysis). The list shows whole titles; a pending file gets a dot. The reader puts
the title first, one line of facts, Edit as a pencil and Delete as the red outline button; a generated page and a page
with a pending change get a bar. The shared Markdown renderer draws tables, so task descriptions get them too. All
buttons are the `.bt` system. Rules: `docs/knowledge/ui/knowledge-page.md`; drawing: `docs/design/knowledge-page-mockup.html`.

Consequences: no new data on the page. Two ideas that need dates on `/kb/tree` are tasks 760 (a "Changed this week"
group) and 761 (a marker for entries not reviewed for a long time).

## D-093 The knowledge base pull request is titled like a pipeline one, and an accepted ADR takes a free number (accepted, 2026-12-05)

Context: pull request #175 (knowledge base updates) could not be merged. Its title came from the default title template,
`[autopilot] Knowledge base updates`, which the repository's title check refuses, while the pipeline titles its own
pull requests as conventional commits. And three accepted ADRs were all named 0034, next to a 0034 already on main:
the keeper picks the number when it writes a proposal, and accept wrote that name as it was.

Decision: the knowledge base pull request takes the title the pipeline would give (`docs(kb): knowledge base updates`
with conventional commits, else the title template). On accept, a new ADR whose number is already taken in the ADR
folder of the branch gets the next free number, in its file name and its heading.

Consequences: a repository that checks titles accepts the pull request; records accepted together never share a number.
References to the old number inside the text of another proposal are not rewritten.

## D-094 A new integration branch starts from origin when the local base is only behind (accepted, 2026-12-05)

Context: the pool run of group #767 cut `integration/20261205-group-767` from the local `main` of the project folder,
which nobody had pulled: it was more than 25 merges behind `origin/main`. Every task of the group built on old code,
and triage parked the main task because the spec files it names were merged after that commit.

Decision: the integration branch is created from the same base the task branches use (`ResolveBaseAsync`):
`origin/<base>` when the local branch is behind it and has no commit of its own, else the local branch. The final PR's
changed files are compared against that base too. The local branch is never changed.

Consequences: a stale project checkout no longer makes a pool run build on old code. A local base with commits of its
own is still used as it is, as for task branches.

## D-095 A merged or closed knowledge base pull request ends what was pending (accepted, 2026-12-05)

Context: the Knowledge page showed "1 change pending in PR #175" after #175 was squash-merged. Pending was the diff of
the touched files against the base branch; a squash merge leaves the branch with its own copies, and #200 changed
`docs/adr/README.md` on main again, so the diff never became empty and the stored state still named #175. The next save
would also have failed: merging main into the branch conflicts on such a file (add/add or the same lines).

Decision: the publisher is asked for the state of the stored pull request (`gh pr view --json state`, the Azure DevOps
status) when the branch differs from the base branch. Merged or closed means nothing is pending: the stored number is
cleared and the branch head is kept with that answer, so later reads do not ask again; an "open" answer is kept 30
seconds. A publisher that cannot answer counts as open. The next save asks afresh and, when the pull request is no
longer open, starts the branch again from the base branch with a merge commit that takes the base branch's files, so the
push stays a fast-forward and nothing conflicts.

Consequences: a closed (not merged) pull request drops its changes from the page and the next pull request; they stay in
the branch history. A page opened within 30 seconds of a merge may still show the old pull request once.

## D-096 Running now follows a research task step by step and keeps a finished task for two minutes (accepted, 2026-12-05)

Context: in the demo video of feature #767 the research task showed one frozen "Working" on the Pool page (the first of
the four implementation steps) for its whole run, then vanished from Running now when the report was ready, so nobody
saw it move or end. Merged tasks vanished the same way.

Decision: a research run reports its own stages, `research` while the agent reads and searches and
`research, adding proposals` while its proposals become tasks, and the slot stepper shows them as Research, Proposals,
Report. The pool status lists the tasks that merged or got their report in the last two minutes (`finished`); Running
now shows each as a muted "done" row with every step done and "Merged" or "Report ready".

Consequences: the research step itself is one long agent run, so its dot stays on Research for most of the run, with
the time beside it. The agent's single actions are not shown in the row.

## D-097 An acceptance gap gets a fix round in the gate, and triage slices only past the size limits (accepted, 2026-12-05)

Context: task 768 (group #767) ran as three slices, passed review and the gate with 5790 green tests, then publishing
refused it because two acceptance tests counted as not covered. The pool master sent it back, the task was triaged
again into four new slices and started over: about three hours of work on a second lap. The project allows 40 files
in one round, so the slices were not needed either.

Decision: the gate computes the acceptance results as before; a failed or not covered acceptance test gets the gate's
one fix round on the same branch, also when the gate passed. The implementer gets each gap with its reason as a point
to fix, and the reviewer reads the change again so its new status counts. Triage gets the size limits of one round in
its prompt and plans slices only when the change would go past them.

Consequences: a gap still open after the round is refused at publishing as before, and the pool's retry rules apply.
A big task now usually runs as one implementer run and one review; it may take longer per run but saves the runs and
test runs of the slices.

## D-098 Test repositories are copied from a template built once per test host (accepted, 2026-12-06)

Context: the CLI test project took 25 to 31 minutes on a loaded Windows computer, and almost all of it was starting
`git` processes: about 11,100 per run, of which about 4,000 only set up test repositories (`git init`, config and a
first commit, 9 calls each). Measurements are in `docs/knowledge/testing/test-repositories-from-templates.md`.

Decision: `TestRepo.CreateAsync` builds each set of files once per test host in a template folder and copies the
folder for every test. A test class does not run `git init` and a first commit itself. Rejected: more test threads (no
gain on a saturated computer, and the limit of four protects the pool tests), a fake git for the pipeline tests, and
merging tests.

Consequences: tests that only need a repository start no process to get it; the command tests run more than twice as
fast. Pipeline, eval and pool tests gain less because their `git` calls are the product's. Copies of one template
share commit hashes.

## D-100 A commit drops install folders and run output in one git call, and a git client reads core.longpaths once (accepted, 2026-12-06)

Context: on a loaded Windows computer each `git` process takes 0.25 to 0.6 s to start, and a pipeline run starts
about 40. A commit of a run reset install folders and run output in two `git reset` calls, and every worktree add
read `core.longpaths` again, although nothing in Autopilot turns it off. Measurements are in
`docs/knowledge/pipeline/git-processes-per-run.md`.

Decision: one `git reset` with both pathspec lists; a pathspec that matches nothing does not fail it. A `GitClient`
that has seen `core.longpaths` on, or turned it on, does not read it again; a new client reads it. Rejected: skipping
the base fetch when the project has no remote, because finding that out costs a `git remote` call in every project
that has one.

Consequences: about one `git` process fewer per commit and per worktree add after the first. A person who turns
`core.longpaths` off while a client lives is not corrected until the next client; worktree adds still pass
`-c core.longpaths=true`.

## D-099 Test databases keep their journal in memory, and the tasks page harness builds its folder once (accepted, 2026-12-06)

Context: a two-minute Microsoft Defender recording on 6 Dec 2026, with pool gate runs going, showed 57,605
real-time scans and 263 s of scan time, mostly files closed by test hosts: 15,325 scans of `.js` files (124 s), from
the Web tests that copy the page modules into a new folder per test, and 26,511 scans of `.db-journal` files (81 s),
from SQLite test workspaces. `git.exe` hardly appeared. Human chose a fix in the tests over antivirus exclusions.

Decision: `SqliteJournal.InMemory` (internal to Autopilot.Core) makes every connection that Autopilot opens use
`PRAGMA journal_mode=MEMORY`. Only the Core, Web and CLI test projects turn it on, in a module initializer; product
defaults do not change, because a journal in memory can leave a database broken after a crash. `TasksHarness` copies
the page modules, the fake DOM and the harness scripts into one folder per test host and runs every scenario there;
the folder is read only after it is built and deleted when the host ends.

Consequences: a test workspace writes no journal file, and the tasks page tests copy about 115 files once per host
instead of per test. Other Web test classes still copy a few modules per test. A test that needs the real journal
behaviour must turn the switch off in the `ProcessState` collection and restore it.

## D-101 Git reads run in-process with libgit2; git.exe keeps every write (accepted, 2026-12-06)

Context: `GitClient` started one `git.exe` per operation, 80 to 600 ms each on the Windows computer that runs the pool;
one run of the CLI tests started 11,917 git processes and one pipeline run 41 of its own. Measurements are in
`docs/knowledge/pipeline/git-reads-in-process.md`.

Decision: ref, commit, tree, config and repository-root reads in `GitClient` run in-process with LibGit2Sharp, opening
the repository for each read; worktrees, add, reset, status, commit, merge, diff, fetch and push stay on `git.exe`.
A repository libgit2 cannot open, and any read that fails in libgit2, is answered by `git.exe`. A fetch from a remote
that is not configured returns git's error line without starting git. The full record is ADR 0047.

Consequences: the CLI tests start 7,356 git processes instead of 11,917 and a pipeline test 20 of its own instead of
41; reads are the cheap calls, so the time saved is smaller than the count. Autopilot ships libgit2's native library
(GPLv2 with the linking exception). `worktree prune` after each remove stays: it also clears worktrees deleted outside
git, and the pool reuses worktree paths.

## D-102 The implementer may git rm files inside its writable paths (accepted, 2026-12-06)

Context: the implementer could not delete a file, so a reviewer finding that asked for a deletion came back every
round (task 762 looped for about five hours). Full record: `docs/adr/0049-the-implementer-may-git-rm-files-inside-its-writable-paths.md`.

Decision: the tool policy allows `git rm [-q|--quiet] [--] <file>...` for a role with writable paths and a write tool;
each path passes the Write checks. Folders, patterns, `..` and other options are denied. Rejected: plain `rm`, a
Delete tool of our own.

Consequences: no path becomes writable that was not; a change to Write checks must also be made in the git rm check.

## D-103 End-to-end test classes carry a trait, and a local run may leave them out (accepted, 2026-12-06)

Context: after D-098 the CLI test project still spent about three quarters of its time in 19 classes that run the
whole pipeline, a pool run or an eval run against a real repository, each test starting dozens of `git` processes.
A person waited for them on every local run.

Decision: these classes have `[Trait("Category", "E2E")]`. A local run while working may use
`dotnet test --filter "Category!=E2E"`; before a push and in CI on all three systems, `dotnet test` runs everything.
No test is skipped, removed or made conditional. A new class of this kind gets the trait.

Consequences: a local run without the end-to-end classes finds most mistakes in minutes; a mistake that only those
classes catch shows in the full run before the push or in CI.

## D-104 The task id can start the first line of the agent's commits and pull requests, as a separate style (accepted, 2026-12-06)

Context: the agent's commits and pull request titles were `type(scope): subject` with the task id only in a
`Refs: #<id>` footer, and the group pull request was `feat(pool): merge N tasks from <branch>`. In a list of
commits or pull requests the task behind a line could not be seen without opening it. The owner asked for the id
at the start, `#784 fix(gate): subject`, the form the owner's other projects use (`#{id} Short description`).

Decision: a third `commitStyle`, `id-conventional`, writes `#<id> ` and then the conventional header in every
commit the pipeline makes (round 1, review rounds, the mockup, the failing tests, unfinished work) and in the
draft pull request title; the whole first line still fits in 72 characters. The `Refs:` footer is left out in
this style, since it would repeat the first line. The final pull request of an integration branch starts with the
group's id when the branch is a group's (`...-group-767`), else with the task's id when one task was merged. An id
that is not a task id (the knowledge base branch's `kb/updates`) gets no prefix. Commits pass
`--cleanup=whitespace`, so a `commit.cleanup=strip` setting does not drop a first line that starts with `#`. This
repository's commit-msg hook and pull request title check accept an optional `#<digits> ` before the type.
Rejected: changing the `conventional` style, because the usual commitlint hooks of other projects reject a subject
that does not start with the type; the default stays `conventional`.

Consequences: a project switches by setting `"commitStyle": "id-conventional"`. The ids are local Autopilot ids,
not GitHub issue numbers, so on GitHub a `#784` in a title may link to an unrelated issue or pull request.

## D-105 A merge that finds the integration branch checked out is not a failure of the task (accepted, 2026-12-06)

Context: a person had the integration branch of group run 767 checked out in a worktree of their own. Task 762
passed review and the gate and was published; its merge then stopped with "The integration branch ... is checked
out in ...". The pool recorded the run as failed, left the task for a person, and the next start ran implement,
review and gate again on one more of the task's 8 budgeted runs. The cause showed only at the merge step.

Decision: `autopilot pool run` checks at its start, and `autopilot doctor` in an `integration branch` line, whether
the integration branch is checked out in a folder that is not the pool's own; if so they name the branch and the
folder and no task starts. When the merge step finds it, the task is parked with the park code `MergeWaiting`: no
failure is counted, the run stays published and the checkpoint keeps the gated head. The re-check or a person puts
the task back, and that pass only merges, as long as the task text is the same and the task branch still points at
the gated head; no agent runs and no run of the task's budget is used. Full record: ADR 0051. Rejected: waiting
inside the merge step, moving the branch under the person's folder, and reusing the held-lock park code.

Consequences: `CONTRIBUTING.md` tells people to use `git worktree add --detach <folder> <branch>` and
`git push . HEAD:<branch>` for a manual merge. A detached checkout left behind is not detected.

## D-106 The gate does not build for a rejection it already knows; a cut-off test run is not judged; waiting is not the task's time (accepted, 2026-12-06)

Context: task 762 ran for about 13 hours. Its reviewer said RequestChanges and its implementer wrote "I did not fix
the finding", yet the gate built and ran the full suite (40 to 60 minutes) before it rejected, three times. A gate
whose test process was killed reported "Test count dropped from 5929 to 5208", and the master passed that on as a
finding. The gate also waited 27 minutes for the gate of task 779 on the same base, and that counted against the
task's 24 hours.

Decision: (1) when the reviewer's verdict for the head is missing or not Approve, the gate rejects on the evidence and
the diff without building or testing, and says "not built or tested: the reviewer did not approve this head" in the
gate log and `gate.json`; an approved head runs as before. (2) A fix round for reviewer findings that commits nothing,
or whose implementer lists the finding in `notFixed` while the reviewer still asks for changes, ends the run for a
person: the pool parks the task (`FindingStands`) without a master run or a retry. (3) A branch test command that
fails while its result files name no failed test was cut off: the first time the gate stops like a timeout and runs
again, a second time it is the finding `tests.cut-off`; `tests.count` is never reported for it. (4) The time a gate
waits for another task's base result is measured, logged, stored as the step `gate-wait` and left out of the task's
hours. Record: ADR 0052.

Consequences: a head without approval costs seconds at the gate. A head the reviewer rejected has no green commit, so
the next attempt starts from the kept branch. The pipeline page does not show `gate-wait` yet.

## D-107 The self-check writes task signals, and the master decides once per problem (accepted, 2026-12-06)

Context: the self-check (D-039) looks at the pool as a whole, so a task that goes in circles is not seen while
other tasks merge: task 762 got the same reviewer finding in round after round on an unchanged head. D-039 also
left the automatic actions for later. This extends D-039; the full record is ADR 0054.

Decision: at each self-check `TaskSignalSensor` reads the stored run data of every running task and appends a
`TaskSignal` pool event (task, kind, verdict, head, facts, evidence paths) for: the same reviewer or gate finding
twice on an unchanged head (`same-finding`, problem); the gate next or started without an Approve for the head
(`gate-without-approve`, warning); no new commit for `pool.taskSignalNoCommitHours` (default 3; `no-commit`,
warning); more than half of the budget used and no gate passed (`budget-half`, warning). One signal per task,
kind and head. No model call, no change, in both modes. While Autopilot mode is on, a problem signal gets one
decision of the pool master from a closed list (park, one more attempt with a note, leave), checked by code,
stored as a `task-signal` decision with Undo; person topics, security and risk paths are parked without the
model. `autopilot pool signals` and the Pool page show the signals.

Consequences: a stuck task is seen with its facts within one self-check after the second round, and in Autopilot
mode it stops spending runs. The strongest action is a park. The head of a review round is not stored, so after a
restart the sensor sees a repeated finding one round later.

## D-108 The pool renumbers a task's ADR when another record took its number (accepted, 2026-12-06)

Context: parallel pool tasks each pick "the next free number" for a new record in `docs/adr`, from the commit they
started on. Task 762 and another task both wrote 0047; the files have different names, so the merge had no conflict
and the branch held two records numbered 0047. `AdrStructureTests` failed, a triage note said "use 0048", the agent
could not finish the renumbering, and the task looped for hours. A person renumbered by hand twice more that day.

Decision (ADR 0053, [the record](docs/adr/0053-the-pool-renumbers-a-task-adr-when-its-number-is-taken.md)):
`AdrNumberRepair` runs in code after the pool merges the base branch into a task branch (the catch-up before the
gate, and the merge that continues a kept attempt) and after it merges a task branch into the integration branch.
A record that is neither on the other side of the merge nor in the merge base is the task's. When such a record
shares its number with a record that is not the task's, it moves with `git mv` to the highest number plus one; its
heading, its row in the index, links to its file and the words `ADR NNNN` on the task's own lines follow; the step
commits `docs(adr): renumber NNNN to MMMM`. Nothing to renumber means no change and no commit. `docs/adr/README.md`
and `DECISIONS.md` merge as a union (`.gitattributes`), so two tasks that both append to them do not conflict. The
prompts tell agents not to renumber by hand. Rejected: a placeholder name until the merge, because it changes the
file name rule, the validator, the Decisions page and the knowledge keeper.

Consequences: a number an agent wrote outside the repository (a summary, an earlier pull request body) can differ
from the final one. The `D-NNN` numbers of this file are picked the same way and are not repaired.

## D-109 A scheduled run may call the Autopilot CLI of its own project (accepted, 2026-12-06)

Extends D-073. Context: a scheduled run could not call `autopilot`, and the `autopilot` on PATH may be an older global
tool. The automations that close merged tasks, report on the pool, triage stale tasks and run the GitHub intake need the
CLI of the build that runs them. Record: ADR 0055.

Decision: the child gets the running build's folder first on PATH, `AUTOPILOT` and `AUTOPILOT_WORKSPACE`. For scheduled
runs only, nine commands are allowed, each with `--project <own key>` fixed: `task list`, `task show`, `task comment`,
`task close-merged`, `list`, `pool status`, `runs`, `intake github`, `stats`. The tool policy denies a second
`--project`, the `--project=other` form, any `--workspace`, a command without the fixed project, `pool run`,
`task close <id>` and the shell metacharacters. The implementer's commands are unchanged.

Consequences: a run can comment on and close merged tasks of its own project, never start a pool, merge, delete or
change settings, and never reach another project.

## D-110 A small change after a passed gate is a delta attempt on the gated head (accepted, 2026-12-06)

Context: task 703 passed review and the gate, and its merge then conflicted in one file because the integration
branch had moved a minute earlier. The pool wrote the conflict into the task text. The stored triage and the run
checkpoint count only for the hash of that text, and the merge step deleted the checkpoint, so the task was triaged
again, implemented in full, reviewed as a whole and gated again, with unchanged requirements and approved code.

Decision (ADR 0056, [the record](docs/adr/0056-a-small-change-after-a-passed-gate-is-a-delta-attempt-on-the-gated-head.md)):
a passed gate with an approving review is kept as `gated.json` in the run folder (`GatedRecord`: the task text and its
hash, the gated head, the approved review rounds). A merge conflict is no longer written into the task text: the merge
step notes it in `gated.json` and the pool writes a `DeltaAttempt` event, so no triage runs. The next attempt is a
delta attempt: the existing continued attempt on the kept branch, merged with the integration branch by the existing
conflicts step, without a new implementer run when nothing else is open. Its reviewer reads `git diff <gated head>
<head>` limited to the files that conflicted or differ from both the gated head and the base. The gate runs as before;
`Evidence.Delta` carries the earlier approved rounds, `evidence.review` needs them and the current verdict to be
approvals, and `PULL_REQUEST.md` lists the rounds. Limits in code: only a head that passed the gate and is on the kept
branch; a delta on a risk path or a protected path, or a conflict resolved by keeping only the task's version, gets
the review of the whole change; the attempt is one run of the task's budget. A person's edit of the task text after a
passed gate takes the same path when triage, shown the gated text, answers `sameScope` (stored by code as
`TriageResult.SameScopeAs`, the hash of the gated text); otherwise the full flow runs. Rejected: leaving the note in
the text but out of the hash; an unlimited diff since the gated head; no review of a conflict resolution; a second
merge mechanism; keeping the gated result in the checkpoint.

Consequences: `gated.json` is one more file of a run folder and `evidence.json` can hold a review history. Files the
delta did not touch rest on the earlier approval and on the gate's build and tests. The triage schema has `sameScope`.

## D-111 A scheduled run may add process-improvement tasks, move them in the pool and read its run folders (accepted, 2026-12-06)

Extends D-109. Context: the daily process review (schedule `process-review`) must read the project's run folders, add
tasks and put a critical one first in the pool. Owner's answer (6 Dec): option A. Record: ADR 0057.

Decision: `pool decisions` and `pool parked` are allowed; `task add` only with the fixed `--label process-improvement`;
`pool add` and `pool move` only with the fixed `--require-label process-improvement`, which makes the CLI refuse, and
change nothing, for a task without the label. A second `--label` or `--require-label` is denied. `pool remove`, `pause`,
`resume`, `unpark`, `clear` and `run` stay denied. The policy gets `ReadOnlyFolders` (Read, Grep, Glob, never writes): a
scheduled run gets its own project's `out` folder, so another project's runs stay unreachable. The prompt is
`docs/schedules/process-review.md`. `task add` and `task comment` accept several unquoted words.

Consequences: a schedule's prompt can create labelled tasks and queue them; the label is the only guard.

## D-123 The task panel always shows the Task, Pipeline and System diff tabs (accepted, 2026-12-08)

Changes D-036. Context: the panel left out the Pipeline tab for a task that never went through the pipeline, and System
diff for a task with no run. The owner reported the tabs as missing: a tab that comes and goes reads as a bug.

Decision: the three tabs always show, in this order, on both pages. A tab with nothing to show is marked (faint label,
hollow ring, hidden " (empty)"), stays clickable and shows one sentence that says why: "No run yet. Triage this task or
add it to the pool to start one.", "No run yet, so there is no change to show.", or, for a tracker work item never
triaged or run, "This work item has not been triaged or run here yet.". The sentence has no button; the next step stays
in the next-step bar (D-087). The first tab rule of D-036 is unchanged.

Consequences: an address ending in `/diff` opens System diff also for a task with no run. On a phone the tab bar scrolls
sideways when it is too narrow, one more exception to "pages scroll as one document".

Changed by #402: the hollow ring is gone. It wrapped under the label in a narrow panel and made the tabs uneven. An empty
tab is the faint label with its title and hidden " (empty)" text.
## D-116 Triage does not ask the pool master again what it answered, and a person's step after the merge is not a blocker (accepted, 2026-12-06)

Context: tasks 763 and 766 looped needs-human, master answer, put-back, needs-human (pool decisions 627 to 630) because
triage asked for a person's step after the merge and the put-back cleared the answer counter. Record: ADR 0062.

Decision: the triage prompt answers `agent-ready` for a step only a person can do after the merge when the text names who
does it, and keeps it as a criterion "After the merge, a person ...". The pool parks (code `MasterStopped`, "triage asked
again after the answer") instead of asking the master when an earlier, not undone master answer of the task was for a
question that shares at least half of its words with the one asked now.

Consequences: no third round; a word match can miss a reworded repeat, which the cap of two answers still ends.
## D-118 ADR and decision numbers come from a counter in the workspace database (accepted, 2026-12-06)

Extends D-109 (the implementer's commands). Context: parallel agents and sessions took the same ADR and `D-` number
(ADR 0058 and D-112 twice); the after-the-fact repair (ADR 0053) covers only ADR files. Record: ADR 0064.

Decision: a table `number_counters` in the workspace database; `NumberAllocator.NextAsync` raises it in one IMMEDIATE
transaction and always returns a number above the highest one in `docs/adr` and `DECISIONS.md` on the base branch, the
integration branches, the `autopilot/*` branches and the checkout. `autopilot adr next --project <key> [--kind
adr|decision]` prints it (four digits for an ADR). The pool implementer may run exactly that command for its own project;
scheduled runs may not. CONTRIBUTING.md and AGENTS.md tell Claude sessions to use it.

Consequences: a number is handed out once, an abandoned record leaves a gap, and `AdrNumberRepair` stays as the safety net.
## D-114 A changed task text starts the next attempt clean from the base (accepted, 2026-12-06)

Context: task 685 (docs-only audit) looped for 7 attempts. The pool master rewrote the task narrower, but each next
attempt still continued the kept branch `autopilot/<id>-attempt-N` with the wrong code from the old text. Record: ADR 0060.

Decision: the run folder holds `attempt-text.txt`, the hash of the task text of the latest attempt. When a kept attempt
exists, the hash differs and the run is not a delta attempt (ADR 0056), the next attempt starts from the base branch and
the kept branch stays untouched. Same text, a delta attempt, or no recorded hash: unchanged. The checkpoint is not used,
because a rejected attempt deletes it.

Consequences: a rewritten task never inherits code the old text produced. A text edit that triage does not tie to the
gated text loses the earlier work on the new branch.
## D-112 A continued attempt starts from the green commit only when a check failed after it (accepted, 2026-12-06)

Context: tasks 696 and 663 lost an already resolved merge with the integration branch at each pool restart, because the
continue logic always went back to `green-commit.txt`. Record: ADR 0058.

Decision: a failed check (green test, gate rejection, check after a merge, a failed slice) writes `red-commit.txt`. A
continued attempt starts from the green commit only when the red commit lies after green and on the kept branch; else it
continues from the kept head. No green file: unchanged.

Consequences: a resolved merge survives restarts; an unchecked broken head is carried on until the next check.

## D-113 In Autopilot mode the master decides the process-improvement Inbox question (accepted, 2026-12-06)

Extends D-111. Context: the Inbox asked a person "Should this process improvement go into the pool?" even in Autopilot
mode, and also for tasks a person builds. Record: ADR 0059.

Decision: the rule skips a task with the label `person` or a text "do not add this task to the pool". In Autopilot mode
the pool runs `ProcessImprovementReview` after each re-check: one master run per task (add or leave out), checked by
`MasterGuard`, `stayHuman` and the safety net, counted in the decision window and the budget. The answer is a
`process-improvement` decision with a reason that a person can undo; "add" puts the task in the pool, undo takes it out.
Approvals on risk or protected paths, secrets, paid work and anything the master does not decide stay for the person.

Consequences: the master may queue a task the owner would have left out. Follow-ups: closing parked tasks whose parent
was split or whose done-proof passed, and other mechanical Inbox kinds.

## D-117 In Autopilot mode the master closes the junk the weekly check finds (accepted, 2026-12-06)

Extends D-113 and D-109. Context: `stale-triage` cannot close tasks. Record: ADR 0063.

Decision: `WeeklyCheckReview` acts on `Weekly check:` comments of the groups `split`, `done` and `duplicate`. Code finds the
evidence (children exist, the commit is in main, the other task is open); without it the task is kept with a comment, with
it one master run confirms and the task is closed. Never a `person` task, a task in the pool or running, or one with an
unmerged `autopilot/<id>` branch. One `weekly-check` decision per task; undo reopens it. Other groups get no action.

Consequences: a wrong confirmation closes a task until undone; the open-PR guard is a branch check.

## D-120 The pool moves itself to a newer green build of main, off by default (proposed, 2026-12-06)

Context: fixes in `main` never reach the running pool without a person. Record: ADR 0067.

Decision: `pool.selfUpdate` (off) enables `autopilot pool self-update`: green commit, publish into a new `app-<sha>`
folder, stop between tasks, start from the new folder, health check, re-point schedules; roll back to the old build when
unhealthy, unless the commit has a database migration, then stop and leave one Inbox item.

Consequences: the pool is stopped while it waits for the running tasks; a migrating bad build needs a person.
## D-119 Documentation does not count as code in the test-change rule (accepted, 2026-12-06)

Context: task 685 (docs-only audit) was approved by the reviewer and rejected by `evidence.test-change`, because every
file outside the test paths counted as code. Record: ADR 0066.

Decision: `gate.docPaths` (default `docs/**`, `**/*.md`, `*.md`) marks documentation. `evidence.test-change` fires only
when a changed file is neither a test nor documentation; code plus docs still needs a test line. Size limits, `paths.*`
rules and the ADR and knowledge-base protections are unchanged. `ConfigLoader` refuses an empty entry.

Consequences: a docs-only task passes without a made-up test; a Markdown file the program reads as code must stay out of
`gate.docPaths`.

## D-121 Resume now by hand starts the pool and cancels the scheduled start (accepted, 2026-12-07)

Context: a pool that paused on the usage limit and then died kept showing "Paused" after a click on Resume now: the
endpoint only deleted the `pool_pause` row, the paused sub-status came from the dead run's events, nothing started,
and the scheduled start after the limit (`autopilot-<project>-resume`) still fired later.

Decision: `POST /pool/resume` (`PoolOperations.ResumeAsync`) lifts the pause, removes the project's scheduled resume
job and, when no run holds the project lock, appends `PoolRunEvent.Resume` to a latest run left in a paused sub-status
and starts `pool run` the way "Resume and run" does (D-049). A live run only gets the lifted pause. The answer keeps
`resumed` and adds `scheduleRemoved`, `started`, `pid` and `message`; the UI shows `message` as its toast. A usage-limit
pause recorded as an infrastructure pause is shown as the usage limit, not as a tool failure.

Consequences: Resume now also overrides a usage-limit pause before its reset time; if the limit is still reached, the
new run pauses again and schedules a new start. With an empty pool nothing starts, but the page stops saying "Paused".

## D-124 The full test suite runs every night on main; pull requests only build (accepted, 2026-12-08)

Supersedes D-028; the reasons are in `docs/adr/0106-pull-requests-are-checked-by-a-build-the-full-test-suite-runs-nightly-on-main.md`. Context: with tests only by hand, a green check meant "it compiles" and failing tests on main went
unnoticed (issue 893 found five). Running the whole suite before every merge is too slow.

Decision: `.github/workflows/build.yml` has two paths. Pull requests and pushes to main build on `windows-latest` and
`ubuntu-latest` (the required checks, job names unchanged) with a NuGet package cache (`actions/cache` keyed on the
project and props files; `setup-dotnet` caching needs lock files, which would mean editing project files). A nightly
schedule (02:00 UTC) and `workflow_dispatch` check out main, build and run `dotnet test Autopilot.slnx` on Windows,
Ubuntu and macOS. A report job then opens an issue labelled `bug` and `tests-red` when a Windows or Ubuntu test job
failed (or comments on the open one), and comments "main is green again" when both passed; it never closes the issue.
macOS is informative only: its failure opens no issue. Only the report job has `issues: write`.

Consequences: a pull request is checked fast and never waits for a macOS runner; a test that fails only on Linux or
macOS shows up the next morning as a task through the GitHub intake. Closing the issue stays with the task that fixed it.

## D-125 The Merge step follows the tracker draft pull request of a single-task run (accepted, 2026-12-12)

Context: a run started with Start (no pool) on an Azure DevOps task publishes a draft pull request there, but the run kept
no address of it, and nothing read its status: the merged pull request lookup of ADR 0121 asks GitHub only, and the
ancestor rule checks only the project base branch (a release task's draft targets the release branch) and misses
squash merges. The Merge step stayed "Review draft" until the work item reached a done state (issue 495).

Decision: a published run stores the web address of its draft pull request (`runs.pull_request`, added in place like
the `agent_runs` columns, no numbered migration, so an older binary still opens the workspace). The web UI reads its
status through `IDraftPullRequestReader` (the command line project supplies the Azure DevOps one: `GetStatusAsync`,
`completed` = merged, `abandoned` = closed without a merge), only for a last run that published a draft the gate passed
and nobody decided yet. Answers are cached per address for 60 seconds (`DraftMerges.Fresh`); the task list never waits
for the tracker and starts a background read when its answer is older, the task's step panel waits for a fresh one. A
completed pull request is recorded as a person's merge on the run (the same record as the Merged button) and, when the
workspace has a copy of the task, as its `released` event with `mergedPullRequest` (ADR 0121); after that the tracker
is not asked again. An abandoned one is only shown on the Merge step. Each review round stores its verdict and its
number of blocking findings on its reviewer step (`outcome`, `details`), so the panel lists the rounds as they ran.

Consequences: with the Pipeline page open, a draft completed in Azure DevOps shows as Merged within about 70 seconds
(the 60-second cache plus the 10-second list refresh); opening the task's panel shows it at the next read. With the
page closed nothing is read and the merge is noticed the next time the page is open. A GitHub draft of a single task
does not exist today (no single-task GitHub publisher), so there is no reader for one; the pool's final pull request
keeps its own path.

## D-126 On Windows, git starts the real git.exe, not the Git\cmd wrapper (accepted, 2026-12-25)

Context: `Git\cmd\git.exe` is a wrapper that starts `Git\mingw64\bin\git.exe`, so every git start by name made two
processes. Under full gate load (issue 907) `git --version` took 384 and 334 ms through the wrapper and 150 and 129 ms
directly, and most of about 400 `git.exe` processes in 30 seconds had the wrapper as parent.

Decision: `GitExecutable` finds the real file once per process (the first `git.exe` in a fully qualified PATH folder,
a `Git\cmd` one, then `..\mingw64\bin\git.exe`) and checks before each start that it is still there. A start named `git`
uses it with what the wrapper set: `MSYSTEM=MINGW64` and `mingw64\bin`, `usr\bin` and `%HOME%\bin` first on the PATH.
Without this a hook does not start when the parent has `MSYSTEM` set. Not found, Linux and macOS: `git` from the
PATH as before. `ShellRunner` command lines are left as they are. Callers and fakes keep saying `git`. See ADR 0265.

Consequences: one process per git call on Windows; a person checks once that fetch and push with a credential helper work.
