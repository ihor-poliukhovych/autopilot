# Decisions

Short records of choices made while building Dev Autopilot. Newest at the bottom.
Status is one of: proposed, accepted, rejected, superseded.

## D-001 A tool, not a demo (accepted)

Dev Autopilot is a reusable tool that anyone can install and connect to their own
project, not a one-off showcase. The example project in `examples/` exists to try the
tool and to run evals.

## D-002 Written from scratch (accepted)

All code and text in this repository are written from scratch. Only general,
widely known engineering ideas are reused (worktree per task, a gate in code,
read-only diagnostics, evals with repeated runs). `VERIFY.md` records the checks
run before each change of visibility.

## D-003 Agent runs through Claude Code on a subscription (accepted)

The agent runs as Claude Code in headless mode (`claude -p`), signed in with a
Claude subscription. No API key is needed or supported for now.

Why: it works with the plan people already have, and Claude Code ships good file and
search tools. Limits are still enforced in code: per-role tool lists on the command
line, isolated settings sources, and a PreToolUse hook that checks every call.

Trade-off: runs use the subscription's usage limits, and turn and token numbers come
from Claude Code's JSON output rather than from our own API client. An API-key runner
can be added later behind the same `IAgentRunner` interface.

## D-004 Local tasks by default, integrations as modules (accepted)

With no configuration the tool reads tasks from `.autopilot/tasks/*.md` and writes
results to `.autopilot/out/`. Integrations are modules switched on in
`autopilot.json`. Azure DevOps (work items and draft pull requests) comes first,
GitHub later.

## D-005 Project settings live in the project, out of the agent's reach (accepted)

Settings are in `.autopilot/autopilot.json` inside the project. The agent cannot
write to `.autopilot/`: the hook denies it and the gate rejects any diff touching it.
Organisation-specific settings stay in the project that uses them.

## D-006 Secrets (accepted)

Secrets are read only from user environment variables with the `AUTOPILOT_` prefix,
for example `AUTOPILOT_ADO_PAT`. Never written to files or settings.

## D-007 Model per role (accepted)

The model is configurable per role in `autopilot.json`. Default: Claude Code's
default model. Eval reports name the model next to every number.

## D-008 Licence (proposed)

MIT.

## D-009 Visibility (accepted)

The GitHub repository starts private. It becomes public only after the owner has
reviewed it and the checks in `VERIFY.md` pass.

## D-010 Publishing is allowed (accepted, 2026-11-26)

The author confirmed that his work agreements allow publishing this tool, which was
written from scratch without any employer or client code or data. The repository is public.

## D-011 Name: Dev Autopilot (accepted, 2026-11-26)

Product name "Dev Autopilot", repository `dev-autopilot`, NuGet package `DevAutopilot`.
Projects and code namespaces are `DevAutopilot.*`, and the default Azure DevOps tag and
the local working folders are `dev-autopilot`. The command stays `autopilot` and the
settings folder stays `.autopilot/`, because people type them by hand.


## D-012 Project data lives in a per-user workspace (accepted, 2026-11-26)

Dev Autopilot is generic: projects are added at run time and none is built in. Settings,
tasks and run output of a project live in a per-user workspace, `%USERPROFILE%\.dev-autopilot`
(`--workspace` or `AUTOPILOT_WORKSPACE` override it), never in the project's repository.
The workspace has one SQLite database `autopilot.db` (Microsoft.Data.Sqlite, numbered
embedded SQL migrations, a `schema_version` table) holding the project registry (key,
display name, repository folder, base branch, task source `local` or `azure-devops`,
settings json), and a `projects/<key>/` folder with `autopilot.json`, `tasks/` and `out/`.
Removing a project only unlinks it; its data is deleted only with `--delete-data --yes`.
`--project` takes a registered key first and otherwise a repository folder, so the
repository-local `.autopilot/` flow keeps working unchanged. Rejected: files only (no
way to list or query projects), and a database per project (harder to list and move).


## D-013 Pool, jobs, runs and schedule live in the workspace database (accepted, 2026-11-26)

The task pool, background jobs, run history, the per-project run lock and the night schedule
are tables in `autopilot.db` (migration 002), not json files next to the project. The
logic is in services in `DevAutopilot.Core` (`PoolService`, `PoolRunner`, `JobService`,
`RunStore`, `ScheduleService`, `ProjectSettingsService`, `WorkItemListService`); the CLI only
parses arguments and prints, so the web UI calls the same services.

- One run per project: a lock row with the process id; a row whose process is gone is stale
  and is taken over. Pool runs, direct `implement` and jobs all take it.
- A job is one detached process with a row (status, current step, times) and `log.txt`.
  Cancel kills that process tree only and frees the lock it held.
- A pool run stops on infrastructure errors (signed out, usage limit, program missing), because
  every later item would fail the same way. Other failures are reported and the run goes on.
- Every run stores the gate verdict ("would have merged") and, once a person records it
  (`decide`), what they did. `stats` counts agreement; trust levels will use it later.
- The schedule uses Task Scheduler (`schtasks`, current user, no administrator rights) or one
  marked crontab line, behind `IScheduler`. Without `--yes` only the plan is printed.
- `merge.by` accepts only `human`. `autoQueue` and `trust` are parsed and validated, with no
  behaviour yet. Azure DevOps `auth: "service-principal"` takes tenant, client id and secret
  from variables named in the settings; values are never stored.

Rejected: a `pool.json` file (no safe concurrent writes, no query), and a job queue daemon
(one detached process per job is enough for a local tool).


## D-014 Local tasks are the hub; trackers sync to them (accepted, 2026-11-26)

Tasks, comments and history of a project are tables in `autopilot.db` (migration 003), with a
number per project that is never reused. `LocalTaskService` holds the logic; `task ...` commands
only parse and print. A registered project whose task source is `local` reads its work items from
these tables, and the gate verdict, triage reason and draft location are appended to the task's
history. A tracker is a thin adapter behind `IWorkItemTracker` (read items in, write labels,
comments, state and draft link out); `TaskSyncService` matches by external id and sends each
comment and result once. See docs/TRACKERS.md.

- The repository-local `.autopilot/tasks/*.md` flow is unchanged for a plain folder. A registered
  project that still has task files in its workspace folder and no database tasks keeps reading
  the files until `task import-files` moves them, so nothing disappears silently.
- Rejected: task files as the single source (no comments or history, no safe concurrent writes,
  nothing to link to a tracker), and a database row per tracker with its own model (every tracker
  would need its own triage, list and pool code).
- The Azure DevOps module still serves its work items directly; moving it onto the sync service
  is a later step.


## D-015 Azure DevOps write-back is idempotent, draft-only and checked in words (accepted, 2026-11-26)

The Azure DevOps module is complete for read and write-back, as services behind interfaces
(`IAzureDevOpsReader`, `IAzureDevOpsWriteback`, `IAzureDevOpsPullRequests`,
`IAzureDevOpsConnectionChecker`) so a UI can call them without the CLI. Settings come from the
project's module settings (`organizationUrl`, `project`, `query`, `auth`, variable names, `stateMap`,
`maxItems`); secrets are only ever environment variable names.

- Every write reads first and changes only what differs. Comments carry a visible `ref:<kind>:<key>`
  line that later calls search for; a visible marker survives HTML sanitising, a hidden one may not.
  Tags and state go in one revision-guarded patch, retried once from a fresh read.
- Items already in a finished state are never moved by `stateMap`.
- Pull requests are drafts. The module has no call to mark ready, vote, auto-complete or complete,
  so merging stays with a person; a test checks that no request it sends can do so.
- The write check uses `validateOnly`, so connection checks never change data. The checks return
  plain words and a fix hint, and are shared by `doctor`, `autopilot ado check` and a future wizard.
- The services have their own types for now. The tracker-neutral `IWorkItemTracker` (D-014) comes from the
  local-tasks work; an adapter maps one to the other after both are merged (see docs/AZURE-DEVOPS.md).

Rejected: updating a comment in place (needs the comment id and loses history), and a hidden
HTML-comment marker (not reliably kept by Azure DevOps).

## D-016 The UI is a local minimal API with static pages (accepted, 2026-11-26)

`autopilot ui` serves `DevAutopilot.Web`: ASP.NET minimal API endpoints and plain HTML, CSS and
JavaScript modules compiled into the assembly. No Node toolchain, no framework, no outside
requests, so the tool stays one package that works offline. Endpoints only call services; the
rules stay in the core library and in `SetupService`, `TaskOperations`, `PoolOperations` and
`RunOperations`, which the tests call through an in-memory host.

- Access: 127.0.0.1 only; changes need a custom header and a matching `Origin`; only local host
  names are served; a strict content policy. The UI is for one person on one computer, not a
  shared server. (The one-time sign-in key was replaced by D-020.)
- Setup is one draft object. The wizard and the settings page edit it and the same code turns it
  into the settings file, so there is one place that decides what a valid project is. The checks
  are the `doctor` checks, run against a temporary copy of the draft. A step passes only if its
  checks ran and passed; the server repeats the cheap ones when creating the project.
- The web project cannot reference the command line project (which references it), so the
  command line supplies the `doctor` checks, the folder defaults and the tracker modules behind
  three small interfaces. Tests replace them with fakes.
- Secrets: only environment variable names are stored. Fields for names refuse values that do not
  look like a name, so a pasted token never reaches the settings file.
- Settings gain an optional `identity` (name and address of the agent's commits), and local tasks
  can be edited (`LocalTaskService.Update`); an edit changes the text hash, so stored triage shows
  as stale. A person's answer to a triage question is added to the task as a comment and as a
  section of its text.
- Rejected: a Node front end (a second toolchain for a local tool), serving the UI on a network
  address with accounts (a different product with a different threat model), and polling the
  filesystem instead of calling the services.

## D-017 Adding a project starts from an analysis of the folder (accepted, 2026-11-26)

A six step wizard asked people for values the folder already knows. Now a person picks a folder and
`ProjectAnalyzer` (core library) suggests every setting; the person reviews and edits.

- Deterministic and read-only: it lists the folder (bounded: dependency and build folders, most dot
  folders and links are skipped, at most 30,000 entries, depth 5) and asks git read-only questions
  (`config --get-regexp`, `for-each-ref`, `symbolic-ref`). No model, no network, nothing written.
- Every value is a `Detected`: the value, the file or rule that produced it, and a confidence
  (high: a file or git setting says exactly this; medium: a convention or a choice among several;
  low: a fallback). Values that are low confidence or unknown become `needsInput` questions; the
  rest is only shown. Secrets are never detected: for Azure DevOps only the variable name is asked.
- A folder inside a repository means the whole repository, because a project is a repository.
- Several stacks in one repository: the root stack (dotnet, node, python, go, rust, maven,
  gradle, in that order) provides the commands, with medium confidence; the other stacks'
  commands are listed as alternatives. Node commands install first, because the gate builds on a
  clean checkout. Python's build is only a syntax check and is marked low.
- Risk paths: conventional folders and file kinds that exist in the folder (project, lock, pipeline,
  settings, migration and infrastructure files), plus a fixed precaution set (`.claude/**`,
  authentication, security, secrets). Context candidates: rule documents (CLAUDE.md, AGENTS.md,
  `.claude/rules`, decision and architecture folders), capped by the 40 KB prompt budget.
- A remote on `dev.azure.com` or `visualstudio.com` (https or ssh) fills organisation, project and
  repository and suggests Azure DevOps; GitHub and others suggest local tasks. Credentials in a
  remote address are dropped.
- The wizard keeps one `ProjectDraft`: Analyze fills it, a single review page edits it and runs the
  same live checks as before, and the old step by step view stays as *Advanced*. The CLI offers
  `project analyze` and `project add --detect`.
- Rejected: asking a model to configure the project (not reproducible, costs subscription use, and
  the result could not be tested); it stays an optional later step (see the roadmap). Also rejected:
  making `init` use the analyzer now, which would change settings of existing projects.


## D-018 Start the Azure CLI by its full path; import is read only (accepted, 2026-11-26)

On Windows `az.cmd` started by its bare name from another process prints "Failed to load python
executable." and exits 1, because the batch file cannot find its own folder. The token provider
resolves `az.cmd` or `az.exe` from `PATH`, starts it by full path and removes `PYTHONHOME` and
`PYTHONPATH` for the child. `autopilot ado import` reads the configured query and writes only local
tasks (matched by work item number, so it is idempotent); it never writes to Azure DevOps. The import is a
core service (`TrackerImportService`) that the command line and the web UI both call; the UI offers a
preview (dry run) first and a confirmed import in the project settings.


## D-019 Rename the product to Autopilot (accepted, 2026-11-27)

The product, repository (`autopilot`), NuGet package id (`Autopilot`), projects and namespaces
(`Autopilot.*`) and the solution (`Autopilot.slnx`) drop the "Dev" prefix. The command stays
`autopilot`. D-011 and the older records keep the old name as history. Check that the NuGet
package id `Autopilot` is free before the first publish; if it is not, only `PackageId` changes.

Compatibility, because real workspaces exist:
- The default workspace is `%USERPROFILE%\.autopilot`. On the first start with the default
  location, if that folder does not exist and `.dev-autopilot` does, the old folder is moved (not
  copied) and a note file is left in it. If both exist the new one is used and a message names the
  old one; nothing is overwritten or deleted. If the move fails, the old folder is used for that run.
  `--workspace` and `AUTOPILOT_WORKSPACE` are unchanged and never trigger a move.
- The default Azure DevOps tag is now the `queryTag` setting, default `autopilot`. A project that
  stores a `query` or a `queryTag` is unchanged; one that relied on the implicit old default must
  set `queryTag` to `dev-autopilot` (or tag its items `autopilot`).
- The scheduled job name is `autopilot-<key>`. A job installed as `dev-autopilot-<key>` keeps
  running; `schedule show` finds it and `schedule remove` / `set` remove it.
- Registered project keys, stored settings and task data are data and are not rewritten. A project
  whose settings name the old solution file (`DevAutopilot.slnx`) needs that command edited.

## D-020 The UI needs no sign-in on this computer (accepted, 2026-11-27)

The tool runs on one local machine and is not hosted, so a one-time link in a log was friction
without much protection. The UI now listens on loopback and needs no key. The protection stays,
invisible: a strict `Host` check (DNS rebinding) and an `Origin` plus custom header check on every
change. A persistent key (`ui.requireKey`, `autopilot ui link`, a one-year cookie) is opt-in for
shared machines and mandatory off loopback. The port is picked once per machine from 5100-5999 and
saved in the workspace so the address is stable. `autopilot ui install` starts it at sign-in with
per-user means only (Startup script, systemd user unit, launchd agent). Tracker lists are cached
for 30 seconds and refreshed in the background, so a page does not wait for the tracker each time.


## D-021 Unattended pool, pool master and integration branch (accepted, 2026-11-28)

The pool can run without a person watching (`pool.unattended`, `pool run --unattended`). A pool master,
a read-only `claude -p` run, answers needs-human questions and classifies failures. The model only
suggests: code checks every answer, parks the task when the topic is in `pool.alwaysAsk`
(secrets, stored data, contracts, paid things, settings, rules), when the answer is not reversible or the
per-run decision limit is used up, and never lets the master touch those topics. All decisions are stored
and a person can undo one; the number of undone decisions is kept for the trust levels.

Up to four agents work at once (`pool.concurrency`, read again before each task starts). Tasks that may
write the same files or depend on each other run one after the other; each task has its own lock and the
budget is shared.

Task PRs go into an integration branch by default (`pool.integration`): the pool merges a task into
`integration/<name>` only after build and tests pass, never into the base branch, never marks a PR ready.
A person merges the one final draft PR. Turning this off is an explicit setting.

Schedules take a date, a repeat, a stop time and a task limit, and a missed run is started at the next
sign-in. Details: [docs/POOL.md](docs/POOL.md).

## D-022 External systems are tools of the agent, built when someone asks (accepted, 2026-11-28)

The agent never learns an external API and never calls one directly: no `az`, `gh`, `curl` or raw REST
in its prompt or its allowed commands. Every external system (a tracker, a git host, CI, logs) is a
connector that offers typed tools with a tier (read, write, destructive), per-project enablement, an
audit record for every write, and one MCP server that hosts them for people, Claude Code sessions and
agent runs.

A connector is built only when someone needs it. No connector is added on speculation. When a user asks
for an integration with a new system, it is implemented as tools on this framework, not as a one-off
script, a direct API call from the agent, or a manual step in the UI.

## D-023 Pool tasks do not wait for each other's files; conflicts are resolved before the gate (accepted, 2026-11-29)

Measured on 29.11: four slots, but on average 1.9 busy. Tasks waited for each other on hot files
(`app.css` held about 14 tasks behind one), and every task was built and tested three times: the base and
the branch in the gate, and again after the merge into the integration branch, inside the merge lock that
all agents share.

Decision: before its gate a task merges the current head of the integration branch into its own branch.
A conflict is resolved in place by one implementer run; when that fails the merge is undone and the
conflict shows at the merge into the integration branch, as before. The gate then checks the files that
will be merged, so the post-merge check is skipped when the merged tree equals the gated tree
(`pool.integration.verify: changed`). `pool.overlap` is `off` by default and the default hot file list is
empty; `serial-list` stays for files that clash without a text conflict, such as numbered migrations.
The gate cache is keyed by tree, not commit, and keeps the branch's result, so the next task's base is
not built again.

Consequences: one full build per task instead of three in the common case, and the merge lock lasts
seconds. A conflict costs one implementer run instead of a whole new attempt. An unresolvable conflict
still parks the task. Alternative rejected: more hot files, which serialized the pool.

## D-024 A task is not triaged while its dependency is still open (accepted, 2026-11-29)

About 50 of 77 Inbox questions on 29.11 asked whether to wait for a dependency that had not merged
("there is no Pipeline/Full folder"). The pool triaged queued tasks ahead of time, also the ones behind a
depends-on.

Decision: background triage skips a task while one of its dependencies is in the pool, and the Inbox hides
the question of a task whose dependency is still open. The task is triaged again when its dependency is
done (the stored verdict goes stale when the integration branch moves).

Consequences: fewer agent runs and an Inbox with only real questions. A question that is about something
else than the dependency waits until the dependency is done.

## D-025 A big task runs as vertical slices on one branch, not as new items (accepted, 2026-11-29)

Triage asked to split tasks that were "too big for one agent task", and neither triage nor the pool
master can create items, so the same question came back after every answer. Splitting into new items is
also wrong in general: tasks can come from an outside tracker, where the tool must not add items on its
own, and a chain of small items costs a full triage, review and gate each and runs one after another.

Decision: a big task gets a plan of 2 to 6 vertical slices and runs as one task on one branch. A slice is
a thin end-to-end change through every layer it needs (a tracer bullet first), with its own tests, that
builds and passes before the next slice starts. Layers (all models, then all endpoints, then the UI) are
not slices. One review, one gate and one merge for the whole task; the gate limits take the slice count
into account. Task 565 builds it.

Consequences: no items are created in a tracker, a person is not asked to split, and each slice is
checked by the build and tests. Splitting into items stays for work that is really independent and can
run in parallel slots.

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

## D-028 GitHub CI builds every PR but runs the tests only by hand, for a few days (accepted, 2026-11-29)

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

## D-036 One detail panel for the Tasks and the Pipeline page, in the look of the GoOps Autopilot Pipelines panel (accepted, 2026-11-29)

The Tasks page and the Pipeline page are two lists with their own filters, but each drew its own detail on the
right, so a task looked different depending on where it was opened. Ihor asked for one panel, and for the
Pipeline part to keep the look of the GoOps Autopilot Pipelines panel, which he likes.

Decision: the detail on the right is one component (`detailPanel` in `pipeline.js`) on both pages. It has the
task number large, the title and the meta line, then the tabs Task, Pipeline and System diff. Task is the
Tasks page's own detail (triage, text, comments, history). Pipeline is the stepper with live sub-steps, Result
and Note, the question card, Cost and Log. It shows only when the task went through the pipeline: a run, a job,
a triage or pool entry (the card is not "outside autopilot"), or stored steps. System diff shows when a diff
page exists. Opened from Tasks the panel shows Task first; opened from Pipeline it shows Pipeline first (System
diff while a draft waits at Merge, Task for a task with no run). Nothing else differs. On the Pipeline page the
tab is kept in the address (`/task`, `/diff`), and a refresh leaves an open Task tab alone, so its form keeps
what is typed. The Pipeline tab follows the GoOps panel's layout: stations on one track, green where the task
has passed, a ring around the current one, small pills for the steps, and labelled sections "Cost ... at API
prices" and "Log". It uses this app's colour tokens, so light and dark both work.

Consequences: a change to the panel shows on both pages. The Tasks page loads no extra list for the panel: the
card comes from its list, and the steps from one small read. A task opened by address beyond the loaded page of
the list reads its own card (`GET /tasks/{id}/card`).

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

## D-045 Opening a task never moves the list (accepted, 2026-11-29)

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

## D-070 A task can store a goal check that Autopilot runs itself, within caps (accepted, 2026-12-02)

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
