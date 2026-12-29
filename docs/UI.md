# The local web UI

`autopilot ui` starts a small web page on your own computer. It is a second way to use the
same services as the command line: the pages call the same code for the task list, the pool,
runs, schedule, settings and the `doctor` checks. Nothing runs in the cloud, nothing is
loaded from the internet, and the page works offline.
The names of the tabs and the words Autopilot uses are in the [glossary](VOCABULARY.md).

```powershell
autopilot ui                       # http://localhost:<port>, opens the browser
autopilot ui --no-open             # do not open the browser
autopilot ui --port 6000           # a port of your choice for this run
autopilot ui --workspace D:utopilot-data
```

There is nothing to sign in to. `autopilot ui` listens on `127.0.0.1`, prints
`http://localhost:<port>/` and opens it. Stop it with Ctrl+C.

**The port** is picked once per machine from 5100-5999 the first time you start the UI, saved in the
workspace and reused on every start, so the address and your bookmarks stay the same. If that port is
busy, the next free one is used for that run (and printed and opened); the saved one is kept.
`--port N` uses N for that run only, and `--port 0` lets the system choose.

**Always on.** The UI can start when you sign in to the computer, without administrator rights:

```powershell
autopilot ui install      # Windows: a script in the Startup folder. Linux: a systemd user unit
                          # (restart on failure, KillMode=process). macOS: a launchd agent (kept alive).
autopilot ui status       # the address, whether it runs, whether it starts at sign-in, key setting
autopilot ui uninstall    # remove it again
```

On Linux a restart, an Update or `systemctl --user stop autopilot-ui` ends only the UI process, and a pool or job
started from the UI keeps working. To stop the unit for good (`systemctl --user disable --now autopilot-ui` or
`autopilot ui uninstall`), first pause the pool with `autopilot pool pause --now` and press Stop on each running job in
the UI. A unit installed by an older version lacks `KillMode=process`; `autopilot doctor` warns and `autopilot ui install`
repairs it.

A UI started this way does not open a browser. The Windows Startup script has no restart on
failure and no log file; run `autopilot ui` in a terminal to see the request log.

**Slow pages.** The footer shows how long the last call took in the browser and on the server. The
terminal that runs `autopilot ui` prints one line per request (`--quiet` turns that off).

## Who can use it

The UI is meant for one person on one computer. The protection is invisible:

- It listens on `127.0.0.1` (and `[::1]`) only.
- Only the host names `localhost`, `127.0.0.1` and `[::1]` are answered. A web page on the internet
  cannot reach the UI by pointing its own name at your computer (DNS rebinding).
- Every change (POST, PUT, DELETE) needs the header `X-Autopilot-Request` and an `Origin` that
  matches the page's own address, so another web page in your browser cannot send changes.
- The pages are compiled into the tool and served with a strict content policy: scripts, styles
  and requests come from the page itself, nothing else.
- Secrets are never shown or stored. Settings hold the *names* of environment variables only. A
  field that should hold a name refuses anything that looks like a pasted token.

### A key, for shared machines

On a computer that other people use, turn on a key:

```powershell
autopilot ui require-key on     # off again with: autopilot ui require-key off
autopilot ui link               # prints http://localhost:<port>/?key=...
autopilot ui link --rotate      # a new key: every browser signed in so far is signed out
```

The key is stored in the workspace and does not change between starts. The link signs a browser in
once: it gets a cookie (`HttpOnly`, `SameSite=Strict`, one year), and the API answers only with it.
The key is required automatically, and cannot be switched off, when the UI is bound to anything but
loopback (`autopilot ui --bind 0.0.0.0`); in that case other host names are served too and the key
is the only protection. Restart a running UI after changing the setting.

### Threat model

What the UI protects against, and what it does not.

| Threat | Handling |
|---|---|
| A web page in your browser sends requests to `localhost` | Changes need a custom header and a matching `Origin`; a page from another site cannot set both. Reads are answered, but the browser does not show the answer to another site. |
| DNS rebinding (a name that points at 127.0.0.1) | The `Host` header must be a loopback name; anything else gets 400. |
| Another person on the same machine | Not stopped by default (any local process can open the port). Turn on the key; it is a speed bump for a casual user, not a boundary against someone who can read your files. |
| Another computer on the network | Not reachable: loopback only. `--bind` beyond loopback forces the key. |
| An agent that Autopilot runs (it executes as you) | It can open the port like any local program. The agent runs behind the hook of Claude Code, and where the Claude Code sandbox runs, also behind that sandbox; deny the UI port there so an agent cannot call the UI. The Claude Code sandbox does not run on native Windows (commands run unsandboxed), so on Windows only the hook applies: turn on the key there with `autopilot ui require-key on`. The key is stored in the workspace, so it only raises the bar for an agent that does not look for it; it is not a boundary (see the row above). Settings that widen rights (settings, risk paths, trust, schedule, merge policy) should be changed from the page only. The real fix is to run agents as a separate operating-system user, which is on the [roadmap](ROADMAP.md#agents-as-a-separate-operating-system-user). |

Not done yet: an action log that shows where each request came from, and the agent deny rule for the
UI port. Both are tracked as tasks.

## Screens

The header has a project switcher, a status chip (*Idle* or *Run active*) and a light/dark switch.
The theme follows the system until you press the switch. The pages work down to phone width.

**Pipeline.** The first page of a project. Every open task is a card in a lane: *Backlog*,
*Triaged*, *In pool*, *Running*, *Gate*, *Draft PR*, *Needs a person* and *Done*. A card shows the
id, title, triage label, risk, and the current step with its elapsed time. Above the board,
*Waiting for a person* lists what needs you now: questions from triage, drafts to review and runs
the gate rejected. The funnel strip shows the median time to merge, the first-pass rate (runs that
passed the gate) and how often a person agreed with the gate; a figure with no data yet is hidden.
A running card opens the live job (steps, latest output, *Stop*); a finished card opens the run.

**Projects.** The projects of the workspace, and *Add a project* (the wizard below).

**Knowledge.** The knowledge base and the architecture decision records on one page (see
[knowledge/ui/knowledge-page.md](knowledge/ui/knowledge-page.md)). The records are the *Decisions* group of the tree:
*New decision* sits on the group row, a row of status chips (All, Accepted, Proposed, Superseded, Other) shows only while
the group is open, and an open record has *Edit*, *Supersede* and *Delete*. There is no Decisions tab; the old
addresses `#/p/<key>/decisions` and `#/p/<key>/decisions/<file>` open the Knowledge page with that group or record open.

**Tasks.** One table, at most 1440px wide: Task (number, title, pool place, what it depends on),
Triage (agent-ready, needs a person or not triaged, with a *stale* mark when the text changed after
triage), Autopilot steps (the seven pipeline dots and the current step, for example "Merge · Review
draft"), Labels and Last. Groups are rows with a task count and a progress bar, their tasks indented
under them. The stats strip above the table (All, Needs a person, Agent-ready, Not triaged, Stale
triage) is also the filter. A click on a row opens the task in the shared panel beside a narrow list;
*Close* brings the table back. For local tasks you can add and edit a task, comment, close and reopen.
*Start* runs one task in the background; *Add to pool* queues it; *Triage* asks the agent to triage it
again. A task that belongs to a tracker is read-only here. See
[knowledge/ui/tasks-page.md](knowledge/ui/tasks-page.md).

**Pool.** The right side starts with the pool card: its state, the integration branch, one main button (*Run pool*; while a run is active it becomes *Follow the run*) and a *...* menu. Under it a five-step strip (Planned, Running, Waiting for you, Final PR, Done) with small chips for what the current step is doing, and a progress strip (done, running, waiting for you, queued) with one line: tasks done, agent runs of the day and a rough time left, or an estimate before the first run. The queue shows five rows, then *Show N more*; each row has the task number, a one-line title, one status and a menu (*Move to top*, *Move up*, *Move down*, *Open task*, *Remove from pool*). Events list what the run did, newest first. *Run pool* asks first: the counts by readiness, the agent runs against the daily limit, the integration branch and the settings in use; *Confirm and run* starts the run (optionally with a limit on tasks). The left column keeps one line per setting: agents at once, the unattended switch, the pool master, the daily limit of agent runs, the usage stop, the integration branch and the schedule (date, repeat, stop time; it is installed only after you confirm the plan; see [POOL.md](POOL.md)). Below the queue: the final PR, parked tasks and the pool master's decisions (with undo). The page refreshes by itself every few seconds. On a phone the order is status, events, queue, then the settings in a closed section.

**Runs.** The current step of an active job with the latest output and a *Stop* button that stops
that one job only (other jobs and the pool run are not touched). Below: how often your decision
matched the gate's verdict, and the history. A run page shows the gate report, the draft
description, the diff and the build log, and two buttons to record whether you merged or rejected
the draft. Merging itself is always done by a person in their own tool.

**Needs a person.** Tasks that triage could not decide, with the agent's question. When the question
has options, each is a button and the recommended one is first and highlighted: one click saves it
(a note in the box is added to it). Or write your own answer. Your answer is stored on the task
twice: as a comment, and as a section of the task text, so the next triage and the agent read it.
The changed text also marks the old triage stale. With *Save and continue* (on by default) the
task is also put in the pool and triaged again; *Triage all answered* does that for every answered
task, one after the other. Saving one answer redraws only that card, and text typed in other
cards is kept. Triage returns the options and its recommendation as fields; results stored before
that are read from the "(A) ... (B) ... I recommend B" wording.

**Settings.** The setup steps below on one page, plus:

- *Merging*: shown as "merged by a person". It cannot be changed.
- *Trust*: `ask`, `safe` or `high`. `ask` means every result waits for a person; it is the only
  level with behaviour today. `safe` and `high` are stored for later (see D-013).
- *Context documents*: edit the files the agents read before each run. The agent cannot change
  them. They must be listed under "Context documents" in the Paths section, and they are read from
  the base branch, so commit them there.

## Releases

A project that defines releases (Settings, "Releases") gets a release selector at the end of the tab row. Releases are
defined by hand (`releases.items`, name, branch, state, optional iteration and dates) or found from branches. Set
`releases.branchPattern` (autopilot.json, or the "Branch pattern" field of the section) to a git branch glob with one `*`,
for example `release/*`. Every branch of `origin` that matches, as the repository already knows it (nothing is fetched), is
listed as an upcoming release named by the part the `*` matched: `release/2026.1` is release `2026.1`. Settings marks these
"from branch" and shows them read only. A release defined by hand with the same name or branch wins. A release found from a
branch is never the current release and never the default for new tasks; only a person sets those. Without a pattern the list
is exactly the hand-defined one. An empty pattern, one without a `*`, or one with more than one is a settings problem.
See [ADR 0085](adr/0085-releases-can-come-from-branches-that-match-a-pattern.md).

## Version and updates
The footer shows the running version and commit (`Autopilot 0.9.3 (abc1234)`). Settings has a group
**Autopilot version** with the same, a *Check for updates* button, the switch for the daily check, and
the **Update** button. When `main` is ahead of the installed commit, a quiet strip under the tabs offers the same button.
It follows the UI tokens in [ui-tokens.md](ui-tokens.md), light and dark, and wraps at phone width.
How the check and the update work: [UPDATE.md](UPDATE.md).

## The add-project wizard

You choose the repository folder and press *Analyze the folder*. Autopilot reads the folder
(it writes nothing, uses no model and sends nothing anywhere) and fills in every setting. The next
page, *Review the project*, shows all of it at once:

- **What still needs you.** Only what the folder cannot tell: a build or test command it could not
  find or only guessed (low confidence), no source folder, a branch it is unsure about, the name of the
  environment variable that holds your Azure DevOps token. Nothing else is asked.
- **Sections** for the project (base branch, key, name), build and test, paths and context
  documents, and the task source. Every prefilled value is editable and sits under a
  *What was detected* list: a *detected* badge, the value, the file or rule that produced it
  ("Solution file Shop.sln", "origin/HEAD points to main", "remote origin is an Azure DevOps
  repository") and a confidence (high, medium or low).
- **Checks.** Every required check runs on the final values: the folder is a git repository, the base
  branch exists, the build and the tests pass on a clean checkout of the base branch (this can take
  a few minutes), the paths exist, and for Azure DevOps the variables are set and the connection works.
  *Create the project* is enabled only when none fails; the server checks again when you create it.
- **The build and the tests run once.** The server keeps the last *passed* build and test result,
  keyed by the build command, the test command, the folder, the base branch and the head commit of
  the base branch (`SetupService`). Opening the review page, pressing *Add*, and the step by step
  route (step 2, summary, *Add*) reuse it, so they run once. A changed value or a new commit on the
  base branch runs them again; a failed or skipped result is never kept. The page says "the last
  passed result is reused", and *Run the checks again* (in the step view *Check this step*) always runs
  them for real. The decision is made on the server; the browser can only ask for a real run
  (`force`), a result or flag it sends is ignored. The cheap checks run every time.
- **A git URL instead of a folder (task 645).** Step 1 takes a folder or a git URL. For an `https://` or ssh URL
  (`ssh://` or `git@host:owner/repo.git`) the page asks for a parent folder (the folder that holds the newest project is
  proposed), shows where the clone goes, and runs `git clone` with your own git credentials (nothing is stored;
  a password or token inside an https URL is refused). The clone is a background job (`POST /wizard/clone`, state
  `GET /wizard/clone/{id}`): the page shows the seconds and the size so far, then analyzes the folder. A target folder
  that exists and is not empty is refused before git runs; a failed clone shows git's own message and output. Git runs
  with the URL and the folder as separate arguments (no shell) and `protocol.allow=never` except https and ssh.
- **A new or empty repository (task 644).** When the checks fail only on the build, the tests or what an empty
  repository lacks (no commit, no commands, no paths yet), the page offers *Add without a passing build and test*,
  off by default, with a warning. After the choice the project is added: empty commands get a placeholder that
  fails on purpose, the first local task *Set up build and test* is created once (with the detected stack in its text),
  and the project's registry settings hold `{"setupWarning":{"task":N}}`. The Pool page of the project shows the
  warning with *Turn the warning off*, and the pool refuses every other task of the project (`PoolRunOptions.SetupTask`)
  until task N is closed (merged) or the warning is turned off (`POST /projects/{key}/setup-warning/off`).
- **No analysis in the wizard.** The agent analysis of the repository (knowledge base proposals) is not
  part of adding a project. It is a button on the Knowledge page, *Analyze the repository*: it reads the
  estimate (`GET /onboarding/estimate`), shows the cost (agent runs, steps, tokens) and asks. Only the
  confirm calls `POST /onboarding/start` with `{ "confirm": true }`; Cancel sends nothing. While it runs
  the page reads `GET /onboarding/state`, and when it finishes it links to the proposals.

What the analysis looks for is described in the decision record D-017 (stacks, commands, writable and
risk paths, rule documents, the task source from the remote). A folder inside a repository means the
whole repository. A folder that is not a git repository is analyzed too, and the checks ask you to
run `git init` and make a first commit. The command line has the same analysis: `autopilot project
analyze <folder>` and `autopilot project add <key> --repo <folder> --detect`.

**History.** The Advanced section of the Settings page starts with a History block (`GET /projects/{key}/settings/history`, ADR 0098): the line "Last changed <time>: <message>" and the last 20 commits of the project's `autopilot.json`, each with a *Show diff* button. It is read only; going back is `autopilot workspace restore <commit> --project <key>`. When the workspace settings could not be versioned, the block says so with the reason.

**Advanced.** *Go through the settings step by step* opens the older six step view of the same
settings. Each step explains what it is for, shows the detected evidence, checks the value live and,
when a check fails, says how to fix it. The checks run the same code as `autopilot doctor`, against a
temporary copy of your draft, so nothing is saved until the end.

| Step | You set | What is checked |
|---|---|---|
| 1 Folder | repository folder, base branch, key | the folder exists and is a git repository root; the branch exists |
| 2 Build and test | the two commands | both run on a clean copy of the base branch, like the gate does (this can take a while) |
| 3 Paths | writable paths, risk paths, context documents | the writable paths exist |
| 4 Task source | local tasks, or Azure DevOps | for Azure DevOps: the variable names, whether each variable is set on this computer (its value is never read into the page), the connection checks of `doctor`, and a paged preview of the work items the query returns |
| 5 Agent | commit name and address, models, limits | the settings are valid |
| 6 Summary | | every required check runs once more; *Create the project* is enabled only when none fails |

A step passes only when its checks ran and passed: a skipped build check does not count. The server
checks again when you create the project, so a script cannot skip the checks either.

After setup the Settings page shows the same sections, each with its own *Check* button and one
*Save settings* button. Nothing is saved when a value is invalid, and the page lists every problem.

## Limits

- *Start* and *Run now* are refused while another run holds the
  project. The pool run is not a job: *Stop* applies to jobs started with *Start*; pause the pool, or stop one slot, from the Pool page. A pool run itself may work on up to four tasks at once (`concurrency`).
- *Needs a person* answers local tasks. For tracker tasks (Azure DevOps, GitHub) the options are shown read-only; answer in the tracker.
- The page does not refresh by itself except while a run is active.
- The Azure DevOps step shows what `doctor` and `autopilot ado check` report (sign-in, query, work
  item read and write, branch rights, branch policy) and the same paged preview as
  `autopilot ado preview`. The preview and the checks change nothing in Azure DevOps.

## For developers

`src/Autopilot.Web` is a class library with a minimal API. `WebUi.Build` takes a `WebUiOptions`;
tests build it with an in-memory server and fakes for the checker, the process launcher, the process
killer and the scheduler. Most endpoints (in `Endpoints.cs`) call one service method; the logic
lives in `SetupService`, `TaskOperations`, `PoolOperations`, `RunOperations` and the core services.
Some routes keep their logic inline in `Endpoints.cs`: the project rename (name check), the task
steps read (it joins the pool state, run folder and stored steps), the usage insights, the deployed
commits and the workspace history, the run and mockup pages, and the publish of all drafts.
The command line project supplies the parts the library cannot reference (the `doctor` checks, the
defaults for a folder, the tracker modules) through `ISetupChecker`, `IAzureDevOpsProbe` and
`IWorkItemSourceFactory`. The pages are plain ES modules in `wwwroot/`, embedded in the assembly.
There is no build step and no package manager.

## Screenshots of the pages

Taken from the running UI on the example project `examples/library-catalogue` after a pool run on three of its tasks
(`autopilot ui`, headless Chromium), by `tools/ui-verify/capture-docs.mjs`. Dark and light follow the system theme.

| | Dark | Light |
|---|---|---|
| **Tasks** | ![Tasks, dark](images/readme-tasks-dark.png) | ![Tasks, light](images/readme-tasks-light.png) |
| **Pipeline** | ![Pipeline, dark](images/readme-pipeline-dark.png) | ![Pipeline, light](images/readme-pipeline-light.png) |
| **Pool** | ![Pool, dark](images/readme-pool-dark.png) | ![Pool, light](images/readme-pool-light.png) |
| **A task** (Pipeline tab: the five steps, who did each, the gate) | ![A task, dark](images/readme-task-dark.png) | ![A task, light](images/readme-task-light.png) |
| **Inbox** | ![Inbox, dark](images/readme-inbox-dark.png) | ![Inbox, light](images/readme-inbox-light.png) |
| **Automations** | ![Automations, dark](images/readme-automations-dark.png) | ![Automations, light](images/readme-automations-light.png) |
| **Add a project** | ![Add a project, dark](images/readme-add-project-dark.png) | ![Add a project, light](images/readme-add-project-light.png) |

What to look at: the Pool image has the integration branch and the *Open the final PR (draft)* action in the header menu; the Inbox image has two questions for a person and two answers of the pool master, each with *Undo*; the A task image has the Gate chips with the CODE badge; the Add a project image ends in "All checks passed". The example run had no gate failure or parked task, so those states are not in the images.

On a phone-width screen:

![Tasks at phone width, dark](images/readme-tasks-phone-dark.png)

Details of every page: [UI.md](UI.md).
