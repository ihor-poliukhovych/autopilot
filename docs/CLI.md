# Command reference and step-by-step guide

The list of every command is in [COMMANDS.md](COMMANDS.md#command-list). This page holds the
long form: a guide for a new user, the common command blocks, and every command with its help text
(taken from `autopilot --help`).
The words Autopilot uses, current and planned, are in the [glossary](VOCABULARY.md).

## Common commands

```
autopilot init                                          # add the tool to a project (settings in the repository's .autopilot/)
autopilot project analyze <folder>                      # what the tool finds in a folder, with the evidence
autopilot project add <key> --repo <folder> --detect    # register it with everything detected
autopilot doctor                                        # check every part of the setup
autopilot run                                           # triage the backlog, implement the agent-ready tasks
autopilot eval                                          # measure it on known tasks, several runs each
```

For a registered project (`--project <key>`) there is also a task pool and background runs:

```
autopilot list                      # open tasks: triage (stale when the text changed), last run, pool
autopilot pool add 12 14            # queue tasks; also: remove, list, move, clear
autopilot pool run --limit 3        # stops on infrastructure errors; writes POOL-REPORT.md; see POOL.md
autopilot task add "title"          # tasks inside Autopilot, no tracker needed (TRACKERS.md)
autopilot ado import --project shop # bring Azure DevOps work items in as local tasks (read only; --dry-run first)
autopilot intake github --project shop --once   # GitHub issues become Inbox tasks (only the import; the built-in automation github-intake also triages, GITHUB-INTAKE.md)
autopilot implement 12 --detach     # run in the background; then: job list | job show <id> --log | job cancel <id>
autopilot implement 12 --no-publish  # keep the draft local even with a tracker publisher; the task is still read from the tracker
autopilot schedule set --at 02:30 --yes   # night run (Task Scheduler on Windows, crontab elsewhere)
autopilot stats                     # how often a person agreed with the gate (worked out from what happens to a change, ADR 0182; `autopilot decide <run> merged` overrides it)
```

Without `--yes`, `schedule set` only prints what it would install. One run per project at a time;
cancelling a job stops that job only. Unattended runs, several agents and the integration branch: [POOL.md](POOL.md).

## Using Autopilot, step by step

For a new user. Each step has a UI way and a command line way; both work on the same data.

1. **Install.** You need the .NET 10 SDK, git and Claude Code (`claude`) on PATH. From NuGet.org:

   ```powershell
   dotnet tool install --global Autopilot
   autopilot --version
   ```

   Update later with `autopilot update` (or `dotnet tool update --global Autopilot`). To build from a
   clone instead, see [GETTING-STARTED.md](GETTING-STARTED.md).
2. **Open the UI** (optional, but the easiest way): `autopilot ui`. It opens
   `http://localhost:<port>` on this computer only. `autopilot ui install` starts it at
   every sign-in.
3. **Add a project.** In the UI: Projects, *Add a project*, and follow the checked wizard.
   On the command line:

   ```powershell
   autopilot project analyze D:\code\shop                  # what it finds, with the evidence (read-only)
   autopilot project add shop --repo D:\code\shop --detect  # register it with the detected settings
   autopilot doctor --project shop                          # every check should say OK
   ```

   Settings, tasks and run output go to the workspace (`%USERPROFILE%\.autopilot`, or
   `--workspace` / `AUTOPILOT_WORKSPACE`), never into the repository.
4. **Sign in to Claude.** Every agent run uses the Claude Code sign-in of this computer
   (a Claude subscription; API keys are not used). In the UI: Settings, group "Claude Code
   account", shows the account; *Sign in again* opens `claude auth login` in a console
   window. Without the UI, run `claude auth login` yourself.
5. **Add tasks.**
   - UI: the Tasks page, new task.
   - CLI: `autopilot task add "Book search returns 500" --project shop --body "what to do and how to check it"`.
   - From Azure DevOps: `autopilot ado import --project shop --dry-run`, then without
     `--dry-run` (read only on the Azure DevOps side, see [docs/AZURE-DEVOPS.md](AZURE-DEVOPS.md)).
     `--release <name>` imports only the items under that release's iteration.
   - Existing task files: `autopilot task import-files --project shop`.
6. **Put tasks in the pool and run it.**
   - UI: the Pool page, *Add tasks*, then *Run pool*. While it works the button is
     *Pause pool*; after a pause it is *Resume and run* (or *Resume now* in the pause block).
   - CLI: `autopilot pool add 12 14 --project shop`, `autopilot pool run --project shop`,
     `autopilot pool pause --project shop`, `autopilot pool resume --project shop`,
     `autopilot pool status --project shop`. A paused pool finishes the tasks it started and
     starts no new one. Unattended runs, several agents and the integration branch:
     [docs/POOL.md](POOL.md). Night runs: `autopilot schedule set --at 02:30 --yes`.
   - **Autopilot mode** is the switch in the UI header (every page, every project). When it
     is on, the pool master answers the questions that normally wait for a person, except
     the categories in `pool.master.stayHuman` (default in Autopilot mode: secrets, paid; a list you write is used as written). Turning it on asks
     you to confirm; each answer it gave is listed on the Pool page with Undo. Merging into
     the base branch always stays with a person.
7. **Watch progress.**
   - **Inbox**: what waits for you (questions, parked tasks, a pause) and what the pool
     master answered today.
   - **Pipeline**: every task as it moves through Triage, Build, Gate, Merge and Done (plus Spec and Verify where the project runs them);
     a click opens the task with its stepper, cost and log.
   - **Pool**: what runs now, the queue, whom each task waits for, the estimate, events and
     settings in effect.
   - **Knowledge**: the project knowledge base the agents read, and the changes they propose
     (also `autopilot kb search`, `autopilot kb proposals list`).
   - CLI: `autopilot list`, `autopilot pool status`, `autopilot runs`, `autopilot job list`.
8. **Answer questions.** When triage needs a person, the task shows in the Inbox (and in
   the Pipeline task panel). Pick an option, add a note if you want, and press *Save answer*;
   the task is triaged again and goes on. From the command line, answer with
   `autopilot task answer <id> --option 1 [--note "..."] --project shop`: it records the answer and
   triages the task again (on a tracker project in Autopilot only; `--post` also posts it to an Azure DevOps item).
   Like *Save and continue* it also puts the task back in the pool when it was in the pool or parked before, or when the
   new triage says agent-ready, and unparks the tasks parked only because they waited on it (one line is printed per
   task put back). `--no-pool` keeps the old behaviour: the pool and the parked list stay as they are.
   A free-text comment with `autopilot task comment <id> "..."` plus `autopilot triage --project shop`
   (add `--record local` to write nothing to the tracker) does the same in two steps. Parked tasks go back with *Retry* or
   `autopilot pool unpark <id> --project shop`.
   An answer in a tracker work item comment is read by triage up to 12,000 characters of comments in all (newest first,
   at most 8,000 for one comment). A cut comment is named in a warning, and a cut newest comment makes triage ask you to
   split or shorten it.
9. **Read the results.** Nothing is merged without a person.
   - A run's draft or rejection: `<workspace>/projects/<key>/out/runs/<id>/`
     (`PULL_REQUEST.md`, `change.patch`, `gate.json`, or `REJECTED.md` with the reasons);
     for a project with a repository-local `.autopilot/`, `.autopilot/out/runs/<id>/`.
   - The pool report: `<workspace>/projects/<key>/POOL-REPORT.md`.
   - Background job logs: `autopilot job show <id> --log`.
   - The UI's log when it starts at sign-in: `<workspace>/ui.log`.
   - `autopilot doctor` writes its build and test logs and prints where they are.
   - Record what you did with a draft: `autopilot decide <run> merged` (or `rejected`).

## Every command

| Command | What it does |
|---|---|
| `autopilot init` | Create .autopilot/ in the project: settings, an example task and a README. |
| `autopilot doctor` | Check the tools, the project and the settings. Prints OK, FAIL, WARN or SKIP for each check. It prints a WARN `home folder` line when the workspace home folder (`~/.autopilot/home/`, see [KNOWLEDGE.md](KNOWLEDGE.md)) exists but cannot be read, for example when it is a link; the agents then run without its entries. A missing or readable folder prints nothing, and so does a project with `"home": false`. When the configured remote is on GitHub it prints a `github base branch review` line: it reads the base branch's rulesets and classic protection with `gh api` (GET only, nothing is changed) and is OK when a rule requires at least one approving review, WARN (with how to add a ruleset) when none does, SKIP when gh cannot read the rules. The Settings page shows the same line. |
| `autopilot triage` | Sort work items into agent-ready and needs-human. A task that is a question is also investigated (see `investigate`). A task with the label `security` stays needs-human until a person answered it (`task answer`, the Inbox; [ADR 0312](adr/0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md)). `--record local` triages with a local answer (`task comment`, an Inbox answer) and stores the result in Autopilot only: no tag, no comment and no `triaged` event reaches the tracker for that run, and the task history says the record is local. It is the way to continue a tracker item without a trace in the tracker; `recordTriage` and the default are unchanged (ADR 0184). |
| `autopilot investigate <id>` | Investigate a task that is a question: a read-only agent reads the code, the git history and the MCP tools the project allows, and writes a report (answer, evidence, scope, options, draft reply). The task then needs a decision, can be closed, or is agent-ready. See [INVESTIGATE.md](INVESTIGATE.md). |
| `autopilot inbox dismiss question <id>` | Hide the current question of a work item from the Inbox (tracker or local tasks). Nothing is written to the tracker; a later triage with a new question shows it again. `inbox restore question <id>` undoes it, `inbox retriage <id>` triages the item again. |
| `autopilot implement` | Implement one agent-ready item: worktree, implementer, reviewer, merge gate, draft. Exit code 0 only when a draft was published. |
| `autopilot run` | Triage every open item, then implement the agent-ready ones. Exit code 1 when something broke. |
| `autopilot eval` | Run the eval cases in .autopilot/evals/ several times each and write a report to .autopilot/out/evals/. Exit code 0 when the eval ran, even with failing cases; 1 when it could not run or stopped on an infrastructure error. |
| `autopilot project` | Register projects in the workspace. Settings, tasks and run output live there, never in the repository. |
| `autopilot project add` | Register a project and create its folder in the workspace. Nothing is written to the repository. `--without-build` is for a repository without a buildable solution: it saves placeholder build and test commands, files the local task "Set up build and test" and holds the pool's other tasks until it is closed (see [ADOPT.md](ADOPT.md#a-repository-without-a-solution-yet)). |
| `autopilot project setup <key> [--undo]` | Analyze the repository again and set what it already says (naming from the history and its instructions, whether the agent reads its rule files); prints each decision and why. `--undo` puts back what the last run changed (ADR 0105). `project add` runs it once by itself. |
| `autopilot project analyze` | Look at a folder and suggest every project setting, with the file or rule behind each value. Read-only: nothing is written and no model is used. |
| `autopilot project list` | List the registered projects. |
| `autopilot project show` | Show one project. |
| `autopilot project remove` | Unlink a project. The repository is never touched; workspace data stays unless --delete-data --yes is given. |
| `autopilot project rename` | Rename a project key: `autopilot project rename <old> <new> [--yes]`. Moves its workspace folder and every row keyed by it, and keeps the old key as an alias, so `--project <old>` and `#/p/<old>/...` still work and name the new key. Refused while a pool run, a job or a triage of the project is active. A dry run without --yes. |
| `autopilot project import-local` | Register a project from an existing .autopilot/ folder: copies its settings and tasks into the workspace and leaves the source untouched. |
| `autopilot workspace` | The workspace folder keeps a local git history of the project settings (only `autopilot.json` and `kb-starters.json`; no remote, nothing is pushed). Every settings save is one commit `settings(<key>): <changed keys>`; a value that looks like a token or password is refused and nothing is written. |
| `autopilot workspace history` | List the settings commits: short hash, time, message. `--project <key>` lists one project (following a rename of its key), `--limit N` (default 20) caps the list. |
| `autopilot workspace restore` | `autopilot workspace restore <commit> --project <key> [--yes]`: show how that project's `autopilot.json` of an older commit differs from the current file. With `--yes` write the old version back through the normal save path (validation and secret check) as a new commit `settings(<key>): restore <hash>`. History is never rewritten. |
| `autopilot workspace research-folder` | The private folders outside the repository that research runs may read, approved by a person (ADR 0117). `research-folder list` shows the approved folders, `research-folder add <folder>` approves one (a person types `yes` at a terminal; a script or an agent is refused), `research-folder remove <folder>` withdraws the approval. Research runs only read them, never write. |
| `autopilot agent-user` | Plan the access rules of a separate local Windows user for agents. Only `agent-user plan` exists; it is a dry run (see below). |
| `autopilot sign-in` | The Claude Code sign-ins of the workspace (ADR 0074): a name and its own config folder (`CLAUDE_CONFIG_DIR`) each. With none added, one sign-in with the default folder is used, as before. `sign-in list` shows them, `sign-in add <name> --config-dir <full path>` adds one, `sign-in remove <name>` removes it (the folder and its login stay). `autopilot doctor` prints one line per sign-in, checked with a real Claude Code call in that folder: signed in, not signed in, or its plan ended or a payment is due (ADR 0348). |
| `autopilot ado` | Azure DevOps: preview the query, check the connection, import work items as local tasks. |
| `autopilot ado preview` | Show the work items the query would read, without changing anything. |
| `autopilot ado check` | Check the Azure DevOps connection: sign-in, query, work item access, branch rights, branch policy. |
| `autopilot ado import` | Import the work items of the configured query as local tasks (read only on the Azure DevOps side). |
| `autopilot ado branch` | Azure DevOps branches: list, create, delete (with protection). |
| `autopilot ado branch list` | List the branches of the repository. |
| `autopilot ado branch create` | Create a branch from the default branch head (or --from). |
| `autopilot ado branch delete` | Delete a branch. Protected branches need --force-name. |
| `autopilot ado pr` | Azure DevOps pull requests: create, update, retarget, abandon, list, show. Writes need --yes. |
| `autopilot ado pr create` | Create a draft pull request. |
| `autopilot ado pr update` | Change the state of a pull request (draft or ready). |
| `autopilot ado pr retarget` | Change the target branch of a pull request. |
| `autopilot ado pr abandon` | Abandon a pull request. |
| `autopilot ado pr list` | List pull requests. |
| `autopilot ado pr show` | Show one pull request. |
| `autopilot ado workitem` | Azure DevOps work items: show, query, create, update, comment. Writes need --yes. |
| `autopilot ado workitem show` | Show one work item. |
| `autopilot ado workitem query` | Run a WIQL query and list the work items. |
| `autopilot ado workitem create` | Create a work item. |
| `autopilot ado workitem update` | Change the title, description or state of a work item. |
| `autopilot ado workitem comment` | Add a comment to a work item. |
| `autopilot ado mcp` | Serve the project's Azure DevOps work items, pull requests and branches as a read-only MCP server over stdio (uses az login). |
| `autopilot task` | Write and manage a project's tasks inside Autopilot (no tracker needed). Needs a registered project. |
| `autopilot task add` | Create a task. |
| `autopilot task list` | List open tasks. |
| `autopilot task show` | Show a task with its comments and history. |
| `autopilot task comment` | Add a comment to a task. On the copy of a tracker item the comment stays in Autopilot: triage reads it as a local answer, and the command says that it is not posted to the tracker (for Azure DevOps it names `autopilot ado workitem comment`). |
| `autopilot task answer <id> [--option N] [--note "..."] [--post] [--no-triage]` | Answer the triage question of a task by option number (1 is option A, as the Inbox card numbers them) and triage the task again with the answer. Gives the same answer the Inbox records: a comment, and for a task of the project itself a section of its text. On a tracker project it is stored in Autopilot only and triage records locally (as `triage --record local`); the tracker gets a comment only with `--post` (Azure DevOps). `--no-triage` records without triaging. |
| `autopilot task update` | Change the title, description or acceptance tests of an existing task that is waiting or parked. Refused for a missing, merged or running task. |
| `autopilot task close <number> [--pr <url>]` | Close a task. It looks for a merged pull request titled `#<number> ` into the base branch (the rule of `task close-merged`, ADR 0148) and, when it finds one, records the merge (the `released` event with the pull request) before closing. `--pr <url>` records that pull request (an http or https address) without a lookup. With no proof, or when the lookup fails (one line says why), the task closes with no merge recorded. |
| `autopilot task reopen` | Reopen a closed task. |
| `autopilot task label` | Add or remove labels on a task. |
| `autopilot task check` | The goal check of a task (`set`, `show`, `clear`): Autopilot runs a command you store and keeps fixing until its exit code is 0, within caps for rounds, minutes and spend (D-071). |
| `autopilot task close-merged` | Close the open tasks whose work is already in the base branch (gate passed; never a parked, queued or running task). |
| `autopilot task import-files` | Load task files (.autopilot/tasks/*.md) into the project's tasks. Safe to repeat: a file already imported is updated, not duplicated. |
| `autopilot ui` | Start the local web UI at http://localhost:<port>. No sign-in is needed on this computer. |
| `autopilot ui restart` | Stop the running UI (found by its pid file), wait until it has exited, and start it again. |
| `autopilot ui install` | Start the UI automatically when you sign in to this computer (no administrator rights). |
| `autopilot ui uninstall` | Remove the automatic start of the UI. |
| `autopilot ui status` | Show where the UI runs, whether it starts at sign-in, and whether a key is needed. |
| `autopilot ui link` | Print the sign-in link for this machine (only when a key is required). |
| `autopilot ui require-key` | Ask for a key before the UI answers (for shared machines). Off by default; always on when --bind is not 127.0.0.1. |
| `autopilot kb` | Search the project knowledge base. |
| `autopilot kb index` | Rebuild the knowledge base search index. Forces a rebuild of every file and prints the counts. |
| `autopilot kb search` | Search the knowledge base; prints ranked chunks with the path and a snippet. Builds or refreshes the index first. |
| `autopilot kb proposals` | List, accept or reject knowledge base proposals. |
| `autopilot kb proposals list` | List the pending knowledge base proposals. |
| `autopilot kb proposals accept` | Apply a pending proposal to the knowledge base files as an uncommitted change. Does not commit. |
| `autopilot kb proposals reject` | Reject a pending proposal. No file changes; an equal proposal is not proposed again. |
| `autopilot kb migrate-context` | Turn every file of the "context" setting into a knowledge entry (kind context, always true, full text, origin path). Removes the setting only after every entry is written; never deletes the original files. |
| `autopilot kb keeper` | Run the knowledge keeper now: it reads the tasks merged since its last run and stores proposals. It skips when nothing was merged and stops when the pool's agent run budget is used up. It never writes knowledge base files. |
| `autopilot kb keeper-stats` | One row per knowledge keeper prompt version (12 hex characters of the SHA-256 of its system prompt plus schema; `(none)` for a person's proposals or ones made before the version was stored): accepted, rejected, pending and the acceptance rate accepted / (accepted + rejected), `-` when both are 0. |
| `autopilot models` | Model and effort selection. |
| `autopilot agent-user plan` | `--sid <SID>` `[--worktrees <folder>] [--install <folder>] [--profile <folder>]`: print the access rules a separate local Windows user for agents would need, one per line as `<Allow\|Deny> <Right> <path>` (Modify on the worktrees root and on each project's run folders, Read+Execute on the install folder, Deny Read on each project's settings files). A dry run: it changes no access list, user or firewall rule (ADR 0111). |
| `autopilot models show` | Print the resolved model and effort of each role, and whether each came from the task, the pool, the project or the built-in default. |
| `autopilot notify` | Notifications to outside tools. |
| `autopilot notify test` | Send a sample payload to notifications.webhook.url and print the result. The secret is never printed. |
| `autopilot feedback` | Feedback and error reports from a script, with preview and confirm. See "Reporting from a script". |
| `autopilot pipelines` | The pipeline strategies a project can pick with the "pipeline" setting. |
| `autopilot pipelines list` | List the pipelines: id, name, description and steps. |
| `autopilot pipelines show` | Print the stages and steps of one pipeline, with parameters. |
| `autopilot update` | Update Autopilot to the newest release from NuGet.org (dotnet tool update). With --from-clone: to the latest commit of main, built in your clone. With --from-feed: from NuGet.org, and the remembered clone is forgotten. Sends no project or user data. |
| `autopilot list` | List the open work items with stored triage (stale when the text changed), last run and pool membership. |
| `autopilot pool` | The queue of work items for the agent. 'pool run' works through it one item at a time. |
| `autopilot pool add` | Add work items to the end of the pool. |
| `autopilot pool remove` | Take a work item out of the pool. |
| `autopilot pool list` | Show the pool in run order: started tasks first, then the rest in list order (ADR 0075). |
| `autopilot pool move` | Move a work item to a position in the pool. |
| `autopilot pool clear` | Empty the pool. |
| `autopilot pool run` | Implement the pool, up to pool.concurrency agents at a time. Stops on infrastructure errors. Task PRs go into the integration branch (pool.integration), never into the base branch. Writes POOL-REPORT.md to the project's workspace folder. Exit code 0 when nothing was rejected or stopped. |
| `autopilot pool settings` | Show the pool settings, or change them with the options. |
| `autopilot pool status` | Who is working on what, what waits and why, the pause, a Claude sign-in whose plan ended (`plansEnded` with `--json`), parked tasks and the master's decisions. |
| `autopilot pool pause` | Pause the pool: no new task starts, started ones finish (with --now they stop at once). 'pool resume' lifts it. |
| `autopilot pool resume` | Lift the pause of the pool (after an infrastructure failure or a used-up budget). |
| `autopilot pool decisions` | What the pool master decided, newest first. |
| `autopilot pool decisions revert` | Undo a decision of the master: its answer is taken out of the task and the task goes back into the pool. |
| `autopilot pool signals` | Task signals the pool self-check wrote: tasks that look stuck, with the facts and where the evidence is. The default is the last 24 hours. `--hours N`, or `--since` and `--until` with a time, set the range; `--json` prints task id, kind, verdict, head, time, facts and evidence paths. |
| `autopilot pool master-review` | Let the pool master answer the needs-human Inbox questions of tasks outside the pool, oldest first, and wait for it. The rules are the pool's: always-ask categories, stayHuman, security, risk paths and paid work stay with a person, and the decision limit and the agent-run budget apply. Each answer is a decision with Undo and the task is triaged again; no task is added to the pool. `--id N` reviews one question; `--json` prints the lines and the summary. Prints `#n answered: ...`, `#n left to you: ...` or `#n not reviewed: ...` per question, then the summary. Exit 0 when the review ran, also when some questions stay; non-zero with the reason when the master is off, the task is not eligible or a review already runs. |
| `autopilot pool parked` | Tasks the pool left for a person, with the reason. |
| `autopilot pool unpark` | Take a task off the parked list and put it back at the end of the pool. The comments written on the task since its last implementer run will be given to the agent and the reviewer. (Not for a task that comes from a tracker: its comments stay untrusted text.) To send it back, comment on it first (autopilot task comment) or give --note. |
| `autopilot pool approve-assertions` | Person only: approve the changed assertions of existing tests that the gate held a parked task for, and put the task back at the gate. |
| `autopilot pool integration` | The integration branch: where task PRs go. Shows the branch and what the pool merged into it. |
| `autopilot pool integration pr` | Push the integration branch and open the final PR into the base branch as a draft (needs the gh program). Autopilot never merges on its own: a person reviews it ("review") and triggers the merge ("merge"), which is bound to the reviewed commit. |
| `autopilot pool integration review` | Record the current head commit of the integration branch (and final PR) as the one you review, and print it. The merge is bound to this commit. |
| `autopilot pool integration merge` | Merge the final PR with gh, only if its head is still the commit you reviewed (gh pr merge --match-head-commit). Refuses when anything changed since the review. |
| `autopilot pool integration new` | Forget the current integration branch (it stays in git); the next pool run starts a new one from the base branch. A running pool switches at its next merge. |
| `autopilot pool integration catch-up` | Merge the base branch into the integration branch with the usual build and test check; the branch moves only if the check passes. `pool run`, triage and `doctor` warn when the branch is behind its base and name this command. |
| `autopilot job` | Background implement jobs started with 'autopilot implement <id> --detach'. |
| `autopilot job list` | List the jobs, newest first. |
| `autopilot job show` | Show one job. |
| `autopilot job cancel` | Stop this one job. Other jobs keep running. |
| `autopilot schedule` | Run the pool every night. Windows Task Scheduler for the current user, a crontab line elsewhere. |
| `autopilot schedule set` | Plan or install a scheduled run of the pool. |
| `autopilot schedule reinstall` | Install again the night schedule and the prompt schedules that are on but have no job in the scheduler (for example after the workspace moved). Lists them first; `--yes` installs. Schedules a person turned off are left alone. `doctor` warns about each missing one. |
| `autopilot schedule catch-up` | Start the scheduled run now when it was missed (the computer was off) and its stop time has not passed. |
| `autopilot schedule show` | Show the night schedule. |
| `autopilot schedule remove` | Remove the night schedule. |
| `autopilot runs` | List the implement runs: the gate's verdict and what a person decided. |
| `autopilot stats [--days N]` | How often the gate and the person agreed (the base for trust levels), plus review outcomes of the last N days (default 30): share of findings fixed and rejected as wrong, and rounds per task (ADR 0154). |
| `autopilot decide` | Record whether a person merged or rejected a run's draft, so agreement with the gate can be counted. Autopilot works the decision out itself (merged unchanged, merged after a person's commit, taken out of the integration branch, reverted, closed unmerged); this command overrides it and is marked as set by a person (ADR 0182). |
| `autopilot mcp` | MCP servers that Claude Code starts during an agent run. |
| `autopilot mcp diagnostics` | Serve the project's diagnostics source (modules.diagnostics) as a read-only MCP server over stdio. |

## Groups of new tasks

`autopilot task add` puts a new task in a group by the scope of its title:

```
autopilot task add "fix(gate): x" --project shop            # Created task 213: fix(gate): x (in group #140 gate)
autopilot task add "fix(gate): x" --parent 12 --project shop  # stays under task 12
```

- A title with a Conventional Commits scope goes into the top-level group named by the scope (ignoring case). The group
  is made when it is missing.
- A title without a scope stays without a group; the Tasks page shows it under "Ungrouped".
- `--parent <n>` gives the parent yourself. An unknown number is refused and no task is created.
- `"tasks": { "autoGroup": false }` in `autopilot.json` turns the rule off (default on). Tracker projects are not grouped.

### Tracker numbers

In a tracker project each item has a copy with its own running number. `"tasks": { "numbers": "tracker" }` in
`autopilot.json` makes `autopilot task` accept and print the tracker's number instead, so `autopilot task show 4711` finds
the copy of item 4711 (ADR 0132). A number that is no tracker id of a copy still means the copy's own number. Default:
`local`. If the tracker cannot be read, the pages show the open copies the workspace last kept.

The same rule applies to tasks added on the Tasks page, by scheduled runs and by the GitHub intake.

## Reporting from a script

Another system or an agent can send a feedback or error report the same way the UI form does: the text is redacted
with the same secret redactor, shown exactly as it would be sent, and sent only after a second, explicit step.

```
autopilot feedback add --kind bug --title "Build fails" --body-file report.md --task 12 --external github:77 --attach logs/
autopilot feedback confirm <preview id>
autopilot feedback list --json
autopilot feedback show <preview id> --json
```

1. **add** reads the body from a file, or from standard input with `--body-file -`. `--kind` is `bug`, `idea` or
   `question`. `--task N` links a task, `--external <system>:<id>` names an outside item, and `--attach` takes a log
   file or a run folder (repeat it for more). It stores the redacted report and prints the text exactly as it would be
   sent, then `Preview id: <id>`. **Nothing is sent.** With `--json` it prints the stored report.
2. **confirm** `<preview id>` sends the previewed text unchanged through the adapter, once, and writes one audit record.
   A report that was edited after the preview is refused: run `add` again to get a new preview. There is no `--yes`
   option; a non-interactive caller must call `confirm` explicitly.
3. **list** and **show** print the stored reports. With `--json` each report has `id`, `status`
   (`previewed`, `sent` or `failed`), `kind`, `title`, `text` (redacted), `adapterResult` (`ok`, `message`) and
   `created` (the issue or task it created, or null).

### Token for an outside tracker

`confirm --token-env NAME` names an environment variable that holds the tracker token. Pass the name, never the
value. The value is not printed, stored or logged. The CLI only checks that the variable is set and writes its name
to the audit record; the adapter reads the token from that variable itself. `--external` must not contain a secret:
a value the redactor would change is refused.

### Limits

- The title is at most 200 characters and the redacted report at most 20,000.
- At most 20 previews and 5 sends per hour.

### Exit codes

| Code | Meaning |
|---|---|
| 0 | Done: previewed, sent, listed or shown. |
| 1 | Refused or failed: size cap, rate limit, unknown or already sent id, edited after the preview, missing token variable, no adapter, or the adapter did not accept the report. The reason is on standard error. |
| 2 | Wrong usage: a missing or invalid option, or a file that does not exist. |

## Pushing tasks from another system

A team that keeps its own task system can push task changes into Autopilot with the CLI. Each task carries the
id it has in the other system, `<system>:<id>`, so a repeated push updates the same task and never creates a
duplicate. This is the inbound half only: Autopilot calls no external service.

The external id is `<system>:<id>`. The system is a lowercase slug matching `[a-z0-9][a-z0-9-]*` (for example
`jira`, `acme-crm`); the id is any non-empty text. A malformed value is rejected with a non-zero exit code and
nothing is created. The external id is shown by `task show`.

### Create or update

```
autopilot task upsert --external jira:ABC-12 --title "Fix the login redirect" \
    --body-file body.md --label bug --label auth --state open --project demo
```

- No task has the id: it is created and its number is printed (`Created task 5: ...`).
- A task has the id: its title, body, labels and state are updated (`Updated task 5: ...`).
- Nothing differs: `Unchanged task 5: ...`, no new history entry. Running the same call twice is safe.
- `--state open|closed` closes or reopens the task; any other value is an error. Left out, the state stays.
- `--body-file <file|->` reads the body from a file or standard input; a missing file is an error. Left out, the body stays.
- `--label` repeats or takes commas. Left out, the labels stay.

### A whole task from JSON

`--from-json <file|->` reads the task from a file, or from standard input with `-`:

```
autopilot task upsert --from-json task.json --project demo
cat task.json | autopilot task upsert --from-json - --project demo
```

```json
{
  "external": "jira:ABC-12",
  "title": "Fix the login redirect",
  "body": "Steps to reproduce ...",
  "labels": ["bug", "auth"],
  "state": "open"
}
```

`external` and `title` are required; `body`, `labels` and `state` are optional. Invalid JSON, a missing
required field or a field of the wrong type is an error with a non-zero exit code, and nothing is created.
An option given on the command line wins over the same field in the file. Standard input can serve only one
of `--from-json -` and `--body-file -`.

### Find and read

```
autopilot task find --external jira:ABC-12 --project demo      # prints: 5 open
autopilot task show 5 --json --project demo
autopilot task list --json --project demo
```

`find` prints the task number and state, and exits non-zero with a message when no task matches. `--json` on
`task show` (under `task`), `task list` and `task find` prints, per task: `number`, `externalIds`, `state`,
`labels`, `poolState`, `branch`, `pullRequest` (null when absent), `costUsd` and `callsWithoutCost`. `poolState` is the
slot state of a task that has a slot (for example `running`), else `parked` for a parked task, else `queued` for a task
in the pool that waits for a run, else `none`. `costUsd` is the
sum of the task's agent calls with a known cost (harness and skipped steps excluded), null when no call has one;
`callsWithoutCost` counts the agent calls not in that sum (running calls included), 0 for a task with no calls.
