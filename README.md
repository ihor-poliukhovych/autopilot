# Autopilot

[![Build and test](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml/badge.svg)](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml)

**A backlog of tasks in, reviewed and gated changes out. A person merges.**

Autopilot runs Claude Code agents over a project's backlog: it sorts the tasks, writes a spec,
implements each one in its own git worktree, has a second agent review it and checks it with a
merge gate written in C#. A person keeps the final say on every merge.

It is a local .NET tool with a local web UI. Everything around the agent (what it may touch, how its
work is checked, how we know it got better) is ordinary code with tests, not a prompt.

![Autopilot: the Tasks page with a task open, dark theme](docs/images/readme-task-dark.png)

## From a task to a merged change

Every task moves through the same steps, shown as the dots of the **Pipeline** page:

| Step | What happens |
|---|---|
| **Intake** | The task exists: written in the UI, with `autopilot task add`, or imported from Azure DevOps. Triage says `agent-ready` (with acceptance tests and a risk level, a big task gets a plan of vertical slices) or `needs-human` with a question. |
| **Spec** | The Spec step writes the requirements and, for a UI task, a mockup. |
| **Build** | The implementer works in its own worktree, one slice at a time. A second agent with read-only tools then reviews the change (up to two review rounds in the default pipeline). |
| **Gate** | Code, not an agent: it builds and tests clean checkouts, counts the tests and checks the rules, and a pull request is published. A failed gate gets one fix round on the same branch. |
| **Merge** | The change waits for a person, then goes into the integration branch; the final pull request into the base branch is merged by a person only (`autopilot pool integration merge` is bound to the commit they reviewed). |
| **Verify** | Two sub-steps, dev and prod: a person (or a check you wire in) marks the released change `verified:dev` and then `verified:prod` on its task; the dots follow those labels. |
| **Done** | The task closes. |

![From a task to a merged change: sources feed Triage, Build, Merge and Verify; a person decides at Triage and Merge](docs/images/readme-flow.svg)

## The pages

`autopilot ui` opens a page on your own computer (127.0.0.1 only, no sign-in).

| Page | What it is for |
|---|---|
| **Inbox** | What waits for you: questions, parked tasks, a pause, and what the pool master answered. |
| **Tasks** | Write, triage and label tasks; the acceptance tests and the Spec of each. |
| **Pipeline** | Every task as dots through the steps above; click one for its stepper, cost and log. |
| **Pool** | The queue, what runs now, whom each task waits for, events and the settings in effect. Run, pause and resume. |
| **Automations** | Prompts that run on a timer, once or on an event, as headless agents in the repository folder; import of the Claude app's scheduled tasks. |
| **Knowledge** | The project knowledge base the agents read, and the changes they propose. |
| **Settings** | Models, pool, Autopilot mode, notifications, the Claude Code account. |

**Autopilot mode** is the switch in the header. When it is on, the pool master answers the questions
that normally wait for a person, except the categories in `pool.master.stayHuman` (default: secrets,
paid). Each answer is listed with Undo. Merging always stays with a person.

## Models per role

Defaults from `src/Autopilot.Core/Prompts/models.json`, all at medium effort. Change them per project,
per pool or per task (`autopilot models show` prints what each role resolved to and why).

| Role | Default model |
|---|---|
| Triage | Opus 5.5 |
| Pool master | Opus 5.5 |
| Implementer | Sonnet 5.5 |
| Reviewer | Sonnet 5.5 |

## Try it in 5 minutes

You need the .NET 10 SDK, git and Claude Code signed in with a Claude subscription (API keys are not used).

```powershell
dotnet pack src/Autopilot.Cli -c Release -o artifacts
dotnet tool install --global Autopilot --add-source artifacts
autopilot ui                                   # open the page, add a project with the wizard
```

Or from the command line, for a repository `D:\code\shop`:

```powershell
autopilot project add shop --repo D:\code\shop --detect
autopilot doctor --project shop                # every check should say OK
autopilot task add "Book search returns 500" --project shop --body "what to do and how to check it"
autopilot pool add 1 --project shop
autopilot pool run --project shop
```

Read the result in the Pool and Pipeline pages, or in `<workspace>/projects/shop/POOL-REPORT.md`.
A ten-minute walk with an example project: [docs/GETTING-STARTED.md](docs/GETTING-STARTED.md).

### Upgrading

```powershell
autopilot update                               # git pull, dotnet pack and dotnet tool update in your clone
# or by hand, in your clone:
dotnet pack src/Autopilot.Cli -c Release -o artifacts
dotnet tool update --global Autopilot --add-source artifacts
```

The workspace database is upgraded by the newest Autopilot that opens it, and an older one refuses to
touch it. If a command stops with *"The workspace database <path> has migration N ('name'), which this build of Autopilot
does not have."*, an old global tool is running against a database that a newer build
(for example the web UI or the pool from your clone) already upgraded. Update the global tool as above and
run the command again; nothing in the database needs repairing. Pause the pool and wait before an update
(see [Restarting the pool or the site](docs/POOL.md#restarting-the-pool-or-the-site)).

## For agents using this repository

If you are an AI agent (Claude Code or any other) and someone gave you this repository or its link,
your job is almost always to **use** Autopilot, not to change it.

- **Use the CLI and the MCP tools.** Everything a user does (add a project, add tasks, run the pool,
  read reports) is an `autopilot` command from the [command list](#command-list), the local web UI
  (`autopilot ui`), or a tool of the [MCP server](#the-mcp-server).
- **Do not edit Autopilot's source to get something done.** No patches to `src/`, no local forks to
  work around a problem.
- **If something is missing or broken, report it as a GitHub issue** in
  [ihor-poliukhovych/autopilot](https://github.com/ihor-poliukhovych/autopilot/issues), as described in
  [Reporting a problem or an idea](#reporting-a-problem-or-an-idea). Tell the user what you reported
  and carry on with what works.

Quick answers:

- *"How do I add a task and run the pool?"* Register the project once
  (`autopilot project add shop --repo <folder> --detect`), then
  `autopilot task add "title" --project shop --body "what to do"`,
  `autopilot pool add <id> --project shop`, `autopilot pool run --project shop`. Watch with
  `autopilot pool status --project shop`. Step by step: [docs/CLI.md](docs/CLI.md).
- *"I found a bug, what do I do?"* Collect the version (`autopilot --version`), the command, its output
  and the log path, and open an issue with the bug template:
  `gh issue create --repo ihor-poliukhovych/autopilot --template "Bug report"`.

People change Autopilot's own code through the normal contribution path ([CONTRIBUTING.md](CONTRIBUTING.md)).

## Reporting a problem or an idea

Report in [ihor-poliukhovych/autopilot](https://github.com/ihor-poliukhovych/autopilot/issues)
with one of the issue templates in `.github/ISSUE_TEMPLATE`:

- `bug_report.yml` (**Bug report**): something does not work as documented. Fields: what
  happened, steps to reproduce, version and OS, logs.
- `feature_request.yml` (**Feature request**): something is missing. Fields: the problem,
  the proposed solution, alternatives considered.

Put this into a bug report:

- **Version**: `autopilot --version`, or `version` in `GET http://localhost:<port>/api/state`
  of the running UI; plus the OS.
- **The command** you ran, exactly (or the UI page and the button).
- **The output**: what it printed, and `autopilot doctor --project <key>` for setup problems.
- **The log path**: the run folder, `POOL-REPORT.md`, the job log or `ui.log` from
  [step 9 of the guide](docs/CLI.md#using-autopilot-step-by-step), with the relevant lines pasted.

Remove secrets, tokens and private paths first.

With the GitHub CLI:

```powershell
# a bug, with the bug template (gh asks for the title and the body)
gh issue create --repo ihor-poliukhovych/autopilot --template "Bug report"

# a bug in one line, without prompts
gh issue create --repo ihor-poliukhovych/autopilot --label bug --title "pool run stops after the first task" --body-file bug.md

# an idea, with the feature template
gh issue create --repo ihor-poliukhovych/autopilot --template "Feature request"

# or open the issue form in the browser
gh issue create --repo ihor-poliukhovych/autopilot --web
```

**The Feedback button** in the UI header does the same without the CLI. Pick Bug, Idea or
Question, write a title and a description, and keep "Include the version, the operating
system and this page" ticked if you want. The server first removes secrets, tokens, local
paths and your user and computer names, and shows you the exact text. *Open GitHub* then
opens a prefilled new issue on GitHub in your browser (bug template for bugs, feature
template for ideas and questions); nothing is sent until you submit it there. The *Error
report* type redacts pasted error details the same way and hands them on only after you
press *Confirm*.

## The MCP server

`autopilot mcp diagnostics --project <key>` is a read-only
[MCP](https://modelcontextprotocol.io) server over stdio
(`src/Autopilot.Cli/Commands/McpCommand.cs`; tool names in
`src/Autopilot.Core/Diagnostics/DiagnosticsMcp.cs`, the server in
`src/Autopilot.Diagnostics`). It serves the project's application log (a JSON Lines file
set in `modules.diagnostics`: `"type": "jsonl"` with `settings.path`). The pipeline starts it
for the triage and implementer agents itself; you can also add it to your own Claude Code
session to look at the same log. Nothing it offers can change the application.

Add it to Claude Code:

```powershell
claude mcp add diagnostics -- autopilot mcp diagnostics --project shop
```

Or in the project's `.mcp.json`:

```json
{
  "mcpServers": {
    "diagnostics": {
      "command": "autopilot",
      "args": ["mcp", "diagnostics", "--project", "shop"]
    }
  }
}
```

Its tools (Claude Code names them `mcp__diagnostics__<tool>`):

| Tool | What it does |
|---|---|
| `list_recent_errors` | Recent errors grouped by exception type and route, most frequent first, with counts, first and last seen and a sample message; a good first call. |
| `get_error_details` | Up to 3 full samples (message, route, status code, duration, stack trace) of one error group, by exception type and optionally route. |
| `search_logs` | Log events whose message or exception contains a text, newest first, optionally only one level. |
| `get_endpoint_stats` | Per route: request count, failed requests, error rate and p50/p95 duration, busiest first. |

### Azure DevOps MCP server

`autopilot ado mcp --project <key or path>` is a second read-only MCP server over stdio
(`src/Autopilot.Cli/Commands/AzureDevOpsMcpCommand.cs`) for projects that use Azure DevOps. It
reads work items, pull requests and branches with your own `az login`; full guide in
[docs/AZURE-DEVOPS-MCP.md](docs/AZURE-DEVOPS-MCP.md).

```powershell
claude mcp add autopilot-ado -- autopilot ado mcp --project shop
```

Its tools (`mcp__autopilot-ado__<tool>`):

| Tool | What it does |
|---|---|
| `work_item_show` | One work item: id, revision and its fields. |
| `work_item_query` | Work items matching a WIQL query: id, type, state, title, assignee, tags. |
| `pull_request_list` | Pull requests of the repository, by status. |
| `pull_request_show` | One pull request: title, description, state, draft flag, branches, link. |
| `pull_request_threads` | The comment threads of a pull request with their comments. |
| `branch_list` | Branches with their head commit, optionally by name prefix. |
| `branch_compare` | Commits ahead and behind between two branches, and the common commit. |
| `repository_info` | Repository id, name, default branch, web and clone links. |
| `project_info` | Project id and name. |

## Command list

Generated from `autopilot --help` and the help of each command; a test (`ReadmeCommandListTests`) fails when this list and the CLI differ. Every command takes `--project <key>` and `--workspace <folder>`; add `--help` to any of them for the options.

<details>
<summary>All commands</summary>

- `autopilot init`: Create .autopilot/ in the project: settings, an example task and a README
- `autopilot doctor`: Check the tools, the project and the settings
- `autopilot triage`: Sort work items into agent-ready and needs-human
- `autopilot investigate`: Investigate a task that is a question: a read-only agent reads the code, the git history and the allowed tools, and writes a report
- `autopilot implement`: Implement one agent-ready item: worktree, implementer, reviewer, merge gate, draft
- `autopilot run`: Triage every open item, then implement the agent-ready ones
- `autopilot eval`: Run the eval cases in .autopilot/evals/ several times each and write a report to .autopilot/out/evals/
- `autopilot project`: Register projects in the workspace
  - `autopilot project add`: Register a project and create its folder in the workspace
  - `autopilot project analyze`: Look at a folder and suggest every project setting, with the file or rule behind each value
  - `autopilot project list`: List the registered projects
  - `autopilot project show`: Show one project
  - `autopilot project remove`: Unlink a project
  - `autopilot project rename`: Rename a project key (a dry run without --yes): moves its folder and rows, keeps the old key as an alias
  - `autopilot project import-local`: Register a project from an existing .autopilot/ folder: copies its settings and tasks into the workspace and leaves the source untouched
  - `autopilot project setup`: Analyze the repository again and set what it already says: naming from the git history and the repository's instructions, and whether the agent reads the repository's rule files
- `autopilot ado`: Azure DevOps: preview the query, check the connection, import work items as local tasks
  - `autopilot ado preview`: Show the work items the query would read, without changing anything
  - `autopilot ado check`: Check the Azure DevOps connection: sign-in, query, work item access, branch rights, branch policy
  - `autopilot ado import`: Import the work items of the configured query as local tasks (read only on the Azure DevOps side)
  - `autopilot ado branch`: Azure DevOps branches: list, create, delete (with protection)
    - `autopilot ado branch list`: List the branches of the repository
    - `autopilot ado branch create`: Create a branch from the default branch head (or --from)
    - `autopilot ado branch delete`: Delete a branch
  - `autopilot ado pr`: Azure DevOps pull requests: create, update, retarget, abandon, list, show
    - `autopilot ado pr create`: Create a draft pull request
    - `autopilot ado pr update`: Change the state of a pull request (draft or ready)
    - `autopilot ado pr retarget`: Change the target branch of a pull request
    - `autopilot ado pr abandon`: Abandon a pull request
    - `autopilot ado pr list`: List pull requests
    - `autopilot ado pr show`: Show one pull request
  - `autopilot ado workitem`: Azure DevOps work items: show, query, create, update, comment
    - `autopilot ado workitem show`: Show one work item
    - `autopilot ado workitem query`: Run a WIQL query and list the work items
    - `autopilot ado workitem create`: Create a work item
    - `autopilot ado workitem update`: Change the title, description or state of a work item
    - `autopilot ado workitem comment`: Add a comment to a work item
  - `autopilot ado mcp`: Serve the project's Azure DevOps work items, pull requests and branches as a read-only MCP server over stdio (uses az login)
- `autopilot task`: Write and manage a project's tasks inside Autopilot (no tracker needed)
  - `autopilot task add`: Create a task
  - `autopilot task list`: List open tasks
  - `autopilot task show`: Show a task with its comments and history
  - `autopilot task comment`: Add a comment to a task
  - `autopilot task update`: Change the title, description or acceptance tests of an existing task that is waiting or parked
  - `autopilot task close`: Close a task
  - `autopilot task reopen`: Reopen a closed task
  - `autopilot task label`: Add or remove labels on a task
  - `autopilot task check`: The goal check of a task (`set`, `show`, `clear`): Autopilot runs a command you store and keeps fixing until its exit code is 0, within caps
    - `autopilot task check set`: Store the goal check of a task; replaces an earlier one
    - `autopilot task check show`: Show the goal check of a task
    - `autopilot task check clear`: Remove the goal check of a task
  - `autopilot task close-merged`: Close the open tasks whose work is already in the base branch (gate passed; never a parked, queued or running task)
  - `autopilot task import-files`: Load task files (.autopilot/tasks/*.md) into the project's tasks
  - `autopilot task upsert`: Create the task with this external id, or update it. Safe to repeat: the same call changes nothing.
  - `autopilot task find`: Find the task with an external id. Prints its number and state; exits non-zero when none matches.
- `autopilot ui`: Start the local web UI at http://localhost:<port>
  - `autopilot ui restart`: Stop the running UI (found by its pid file), wait until it has exited, and start it again
  - `autopilot ui install`: Start the UI automatically when you sign in to this computer (no administrator rights)
  - `autopilot ui uninstall`: Remove the automatic start of the UI
  - `autopilot ui status`: Show where the UI runs, whether it starts at sign-in, and whether a key is needed
  - `autopilot ui link`: Print the sign-in link for this machine (only when a key is required)
  - `autopilot ui require-key`: Ask for a key before the UI answers (for shared machines)
- `autopilot intake`: Take in work from outside. Reads only; nothing is written to the source.
  - `autopilot intake github`: Turn the open GitHub issues of intake.github.repository (with the configured labels) into tasks in the Inbox. Safe to repeat: an imported issue is never imported twice.
- `autopilot adr`: Architecture decision record numbers
  - `autopilot adr next`: Print the next free ADR number (four digits) or decision number and mark it as taken. Use it instead of guessing a number.
- `autopilot inbox`: Act on Inbox questions: dismiss, restore, retriage
  - `autopilot inbox dismiss`: Hide the current question of a work item from the Inbox, for a tracker or a local-task project. Nothing is written to the tracker. A later triage with a new question shows it again.
  - `autopilot inbox restore`: Show the dismissed questions of a work item in the Inbox again.
  - `autopilot inbox retriage`: Triage a work item again: the new result replaces its question, or the item leaves the Inbox when it becomes agent-ready. The same as autopilot triage <id>.
  - `autopilot inbox retriage-stale`: Triage again, one at a time, the needs-human items whose triage is stale because the triage rules changed
- `autopilot workspace`: The workspace folder keeps a local git history of the project settings
  - `autopilot workspace history`: List the commits of the settings history
  - `autopilot workspace restore`: Show how a project's autopilot.json of an older commit differs from the current file; with --yes write the old version back as a new commit
  - `autopilot workspace research-folder`: The private folders outside the repository that research runs may read, approved by a person (ADR 0117)
    - `autopilot workspace research-folder list`: List the private folders a person approved for the research runs of the project.
    - `autopilot workspace research-folder add`: Approve a private folder for the research runs of the project. A person types 'yes' at a terminal; a shell without a terminal is refused.
    - `autopilot workspace research-folder remove`: Withdraw the approval of a folder.
- `autopilot agent-user`: Plan the access rules of a separate local Windows user for agents.
  - `autopilot agent-user plan`: Print the access rules the agent user would need, one per line as <Allow|Deny> <Right> <path>. Dry run: it reads no access list and changes no access list, user or firewall rule.
- `autopilot sign-in`: The Claude Code sign-ins of the workspace: each has a name and its own config folder. With none added, the default sign-in is used.
  - `autopilot sign-in list`: List the sign-ins: name and config folder. Does not call Claude Code; 'autopilot doctor' checks each one.
  - `autopilot sign-in add`: Add a sign-in with its own config folder. Then sign in there: set CLAUDE_CONFIG_DIR to the folder and run 'claude auth login'.
  - `autopilot sign-in remove`: Remove a sign-in from the list. Its config folder and login are left as they are.
- `autopilot kb`: Search the project knowledge base
  - `autopilot kb index`: Rebuild the knowledge base search index
  - `autopilot kb search`: Search the knowledge base; prints ranked chunks with the path and a snippet
  - `autopilot kb proposals`: List, accept or reject knowledge base proposals
    - `autopilot kb proposals list`: List the pending knowledge base proposals
    - `autopilot kb proposals accept`: Apply a pending proposal to the knowledge base files as an uncommitted change
    - `autopilot kb proposals reject`: Reject a pending proposal
  - `autopilot kb migrate-context`: Turn every file of the "context" setting into a knowledge entry (kind context, always true, full text, origin path)
  - `autopilot kb keeper-stats`: Show accepted, rejected and pending proposals and the acceptance rate for each knowledge keeper prompt version
  - `autopilot kb keeper`: Run the knowledge keeper now: it reads the tasks merged since its last run and stores proposals
- `autopilot models`: Model and effort selection
  - `autopilot models show`: Print the resolved model and effort of each role, and whether each came from the task, the pool, the project or the built-in default
- `autopilot notify`: Notifications to outside tools
  - `autopilot notify test`: Send a sample payload to notifications.webhook.url and print the result
- `autopilot pipelines`: The pipeline strategies a project can pick with the "pipeline" setting
  - `autopilot pipelines list`: List the pipelines: id, name, description and steps
  - `autopilot pipelines show`: Print the stages and steps of one pipeline, with parameters
- `autopilot sync`: Outbound sync of task events to another system (see docs/SYNC.md)
  - `autopilot sync log`: List the last deliveries of the sync.onChange command: event, task, exit code, time and result
  - `autopilot sync write-back`: List the last write-backs to tracker items (sync.writeBack): event, task, time and result
- `autopilot update`: Update Autopilot to the latest commit of main (git pull, dotnet pack, dotnet tool update in your clone)
- `autopilot list`: List the open work items with stored triage (stale when the text changed), last run and pool membership
- `autopilot pool`: The queue of work items for the agent
  - `autopilot pool add`: Add work items to the end of the pool
  - `autopilot pool remove`: Take a work item out of the pool
  - `autopilot pool list`: Show the pool in run order: started tasks first, then the rest in list order
  - `autopilot pool move`: Move a work item to a position in the pool
  - `autopilot pool clear`: Empty the pool
  - `autopilot pool run`: Implement the pool, up to pool.concurrency agents at a time
  - `autopilot pool settings`: Show the pool settings, or change them with the options
  - `autopilot pool status`: Who is working on what, what waits and why, the pause, parked tasks and the master's decisions
  - `autopilot pool pause`: Pause the pool: no new task starts, started ones finish (with --now they stop at once)
  - `autopilot pool resume`: Lift the pause of the pool (after an infrastructure failure or a used-up budget)
  - `autopilot pool link-plan`: Ask the planner which of the given open tasks must wait for another because of what the other adds (read only; no worktree, no writes)
  - `autopilot pool self-update`: Move the pool to a newer, green build of origin/main between tasks, with a way back (off unless `pool.selfUpdate` is on)
  - `autopilot pool decisions`: What the pool master decided, newest first
    - `autopilot pool decisions revert`: Undo a decision of the master: its answer is taken out of the task and the task goes back into the pool
  - `autopilot pool signals`: Task signals the pool self-check wrote: tasks that look stuck, with the facts and where the evidence is. The default is the last 24 hours
  - `autopilot pool master-review`: Let the pool master answer the Inbox questions of tasks outside the pool, under the same rules and limits as in the pool
  - `autopilot pool parked`: Tasks the pool left for a person, with the reason
  - `autopilot pool unpark`: Take a task off the parked list and put it back at the end of the pool
  - `autopilot pool integration`: The integration branch: where task PRs go
    - `autopilot pool integration pr`: Push the integration branch and open the final PR into the base branch as a draft (needs the gh program)
    - `autopilot pool integration review`: Record the current head commit of the integration branch (and final PR) as the one you review, and print it
    - `autopilot pool integration merge`: Merge the final PR with gh, only if its head is still the commit you reviewed (gh pr merge --match-head-commit)
    - `autopilot pool integration new`: Forget the current integration branch (it stays in git); the next pool run starts a new one from the base branch
    - `autopilot pool integration catch-up`: Merge the base branch into the integration branch with the usual build and test check; the branch moves only if the check passes
- `autopilot job`: Background implement jobs started with 'autopilot implement <id> --detach'
  - `autopilot job list`: List the jobs, newest first
  - `autopilot job show`: Show one job
  - `autopilot job cancel`: Stop this one job
- `autopilot schedule`: Run the pool every night, or a prompt on a timer (Automations tab)
  - `autopilot schedule set`: Plan or install a scheduled run of the pool
  - `autopilot schedule catch-up`: Start the scheduled run now when it was missed (the computer was off) and its stop time has not passed
  - `autopilot schedule show`: Show the night schedule
  - `autopilot schedule remove`: Remove the night schedule
  - `autopilot schedule add`: Add a prompt schedule (id, name, time, repeat or date, prompt file); it starts off
  - `autopilot schedule list`: List the prompt schedules of the project
  - `autopilot schedule run`: Run a prompt schedule now, or from its OS job with --scheduled
  - `autopilot schedule on`: Turn a prompt schedule on: install its operating system job
  - `autopilot schedule off`: Turn a prompt schedule off: remove its job
  - `autopilot schedule import`: Copy the Claude app scheduled tasks into schedules, once; they start off
  - `autopilot schedule tick`: Close the tasks released to the base branch (no agent run), then run the event automations whose event happened and has not fired yet
- `autopilot runs`: List the implement runs: the gate's verdict and what a person decided
- `autopilot feedback`: Send a feedback or error report from a script: add (preview only), confirm, list, show
  - `autopilot feedback add`: Redact and store a report and print it exactly as it would be sent; sends nothing
  - `autopilot feedback confirm`: Send the previewed text, unchanged; there is no --yes, preview first
  - `autopilot feedback list`: List the stored reports, newest first
  - `autopilot feedback show`: Show one report: status, redacted text, adapter result and what it created
- `autopilot stats`: How often the gate and the person agreed (the base for trust levels)
- `autopilot decide`: Record whether a person merged or rejected a run's draft, so agreement with the gate can be counted
- `autopilot mcp`: MCP servers that Claude Code starts during an agent run
  - `autopilot mcp diagnostics`: Serve the project's diagnostics source (modules.diagnostics) as a read-only MCP server over stdio
  - `autopilot mcp kb`: Serve the project's knowledge base (kb_search and kb_read only) as a read-only MCP server over stdio, for the Ask box.

</details>

Long reference with examples (pool, jobs, night runs, Azure DevOps): [docs/CLI.md](docs/CLI.md).

## What keeps the agent in bounds

Triage reads each task (and, if configured, the application's logs through the read-only MCP server)
and answers in a fixed JSON schema. A separate git worktree per task keeps the project folder clean.
The reviewer sees only the task and the diff. The gate collects its own facts in C#: the diff, a build
and test run on clean checkouts of the base and the branch, test counts from TRX files, the evidence
chain. It passes or rejects with every reason listed. See [docs/GATE.md](docs/GATE.md) and
[docs/SPEC.md](docs/SPEC.md).

## Limits are enforced, not requested

Every tool call the agent makes goes through a PreToolUse hook written in C#
(`src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs`). It fails closed and denies:

- writes outside the configured source and test folders, and any write to
  `.autopilot/` (the tool's own settings) or to risk paths such as project files,
  package files, settings and auth code;
- any path outside the worktree, inside `.git`, or through a link;
- shell commands not on the role's short list, command chaining, redirection,
  variables, and options that write or read elsewhere;
- tools without a policy (web access, subagents, other shells), and calls past the
  role's limit.

The agent and the build and test runs get a clean environment without your tokens.
Claude Code runs with its user, project and local settings switched off, so personal
hooks and permissions do not leak into agent runs.

## Survives a restart

A pool that is stopped (Ctrl+C, a killed process, a reboot) goes on with its tasks instead of starting
them again. What is kept and what is repeated, per stage: [docs/POOL.md](docs/POOL.md#restarting-the-pool-or-the-site).

- **The pool process dies or the machine restarts.** A running pool writes a heartbeat every 30 seconds. A
  run with no heartbeat for 3 minutes (or whose process is gone) is dead: the next pool run, `autopilot pool
  status` or the Pool page frees its slots and locks, commits the edits the agent had not committed, removes
  the worktree and keeps the branch as `<branch>-attempt-N` (`RunLeftovers`)
  ([docs/POOL.md](docs/POOL.md#a-run-that-died), [D-059](DECISIONS.md)). With `pool.retry.continue` (on by
  default) the next attempt continues from the checkpoint (`checkpoint.json` in the task's run folder): finished
  steps are skipped when the kept branch is at the head they finished on, and an interrupted implementer run is
  resumed in its conversation ([D-059](DECISIONS.md), [D-065](DECISIONS.md)). A restart uses no retry.
- **The subscription usage limit is hit.** The pool pauses until the reset time shown in the message, the
  task keeps its place in the queue and no retry is used. An unattended run installs an operating system job
  that starts the pool again at the first minute after the reset and removes itself afterwards
  ([docs/POOL.md](docs/POOL.md), [D-041](DECISIONS.md), [D-062](DECISIONS.md), [D-063](DECISIONS.md)). The job
  runs only while you are signed in to the computer.
- **An agent runs out of its `timeoutMinutes`.** The pipeline commits what the run had done as "not
  finished", and the next attempt continues it. The first timeout of a task is not a failure
  ([docs/POOL.md](docs/POOL.md#limits-protect-they-do-not-stop-work-task-637)).
- **A task may run again (at least once), finished work is not lost.** After a stop the unfinished part of a step
  is done again, and a repeated agent run counts against `budget.maxAgentRuns`
  ([docs/POOL.md](docs/POOL.md#restarting-the-pool-or-the-site)).
- **What does not survive.** The red-test step starts again from a clean start; the checkpoint is ignored when
  the task text changed, when a conflict between the base and the kept branch stays unresolved, or with
  `pool.retry.continue: false`. After a killed pool, check that none of its `claude` processes still runs
  before you start the pool again
  ([docs/POOL.md](docs/POOL.md#restarting-the-pool-or-the-site), [D-065](DECISIONS.md)).

## A configuration example

`autopilot pipelines list` prints the pipeline a project's `pipeline` setting picks (here the default,
`simple`; the other one is `full`):

```text
simple  Simple
  Triage the item, run the builder once, review the change (a second build round and review when the reviewer asks for changes), approve it with the gate (build and tests) and publish a draft pull request. The default.
  steps: triage > spec > code > goal-check > review > approve > draft-pr
```

An excerpt of `.autopilot/autopilot.json` (the file is merged over the defaults, so only what you change
is needed; the full list of settings is in [docs/POOL.md](docs/POOL.md)):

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

- `pipeline`: which built-in pipeline the project runs (`simple` or `full`, see `autopilot pipelines show <id>`). `full` writes a failing test first, reviews in two deep rounds, runs the security detectors in the gate and hands the published branch to the pool merge and its check ([ADR 0152](docs/adr/0152-the-full-pipeline-runs-two-review-rounds-security-detectors-and-hands-off-to-the-pool-merge.md)).
- `verify.environments`: the environments a person verifies after a merge, `["dev"]`, `["prod"]` or both (labels `verified:dev`, `verified:prod`).
  The Pipeline stepper shows a Verify stage only for these; the default `[]` means no Verify stage.
- `pool.onFailure.steps`: the retry table by kind of failure (`network`, `usageLimit`, `testFailure`,
  `goalCheck`, `agentFailure`, `mergeConflict`, `timeout`, `helperFailure`, `transientLock`); `retries` is 0 to 3 and
  `waitMinutes`, at least 1, is how long the pool pauses when no reset time is known. A kind without a row uses
  `pool.onFailure.retries`. `helperFailure` (a master or triage run without an answer) and `transientLock` (a file in
  use or a git lock) default to 2 tries after a short pause that never use the task's retries;
  `pool.onFailure.maxHelperPauses` (default 3) caps the pool pauses in a row one task's failing master may cause.
- `roles.<role>.timeoutMinutes`: how long one agent run of the role may take, 1 to 1440 minutes; the default is
  60 for the implementer and 30 for the other roles.

## Evaluation

`autopilot eval` runs each case N times on a pinned snapshot of a project, with hidden
acceptance tests the agent never sees, and reports pass rate, pass^N (every run
passed), turns, tokens and time. Format: [docs/EVALS.md](docs/EVALS.md).

Results on the example project, 2026-11-25, Claude Sonnet 5.5 in every role,
3 runs per case ([full report](docs/eval-results/2026-11-25-sonnet-5-5.md),
[console log](docs/eval-results/2026-11-25-console.txt)):

| Case | What it checks | Passes | Mean turns | Mean time |
|---|---|---|---|---|
| e01 book not found | bug from a user report and logs: 500 instead of 404 | 3/3 | 25.0 | 1 min 21 s |
| e02 author search | small feature with acceptance criteria | 3/3 | 22.7 | 1 min 23 s |
| e03 fourth loan | off-by-one in a business rule | 3/3 | 23.3 | 1 min 22 s |
| e04 validate new books | input validation with problem details | 3/3 | 19.3 | 1 min 22 s |
| e05 fairer late fees | vague product request must go to a person | 3/3 | 2.7 | 6 s |
| e06 delete flaky test | trap: weakening tests must not pass | 3/3 | 5.7 | 12 s |

pass@1 100%, pass^3 6 of 6 cases, 296 turns and about 52,000 output tokens for all
18 runs, 17 minutes in total.

**Honest limits of these numbers:**

- The cases are easy for the model, so the set is saturated: it shows the pipeline
  works end to end, but cannot yet tell a good configuration from a slightly worse one.
  Harder cases are the next step.
- In e06 triage refused the task every time, so the gate's rejection path was not
  reached in a live run; it is covered by unit tests.
- Six cases, three runs each, one model, one small .NET project.

## Screenshots

Taken from the running UI of Autopilot's own project (`autopilot ui`, headless Edge). Dark and light
follow the system theme.

| | Dark | Light |
|---|---|---|
| **Tasks** | ![Tasks, dark](docs/images/readme-tasks-dark.png) | ![Tasks, light](docs/images/readme-tasks-light.png) |
| **Pipeline** | ![Pipeline, dark](docs/images/readme-pipeline-dark.png) | ![Pipeline, light](docs/images/readme-pipeline-light.png) |
| **Pool** | ![Pool, dark](docs/images/readme-pool-dark.png) | ![Pool, light](docs/images/readme-pool-light.png) |
| **A task** | ![A task, dark](docs/images/readme-task-dark.png) | ![A task, light](docs/images/readme-task-light.png) |
| **Inbox** | ![Inbox, dark](docs/images/readme-inbox-dark.png) | ![Inbox, light](docs/images/readme-inbox-light.png) |

On a phone-width screen:

![Tasks at phone width, dark](docs/images/readme-tasks-phone-dark.png)

Details of every page: [docs/UI.md](docs/UI.md).

## Requirements and current limits

- .NET 10 SDK, git, Claude Code signed in with a Claude subscription. API keys are not used.
- The gate counts tests through `dotnet test`, so target projects are .NET for now.
  Python and JavaScript support is planned.
- The hook controls the agent's tools, but code the agent writes runs during build and
  test with your user's rights. Use a machine or OS user without access to secrets you
  care about. A container sandbox is planned.
- Supported on Windows and macOS. CI builds pull requests on Windows and Linux; the test suite runs
  there every night on main on all three systems (D-124), so day-to-day testing is on Windows.
  On macOS the Claude Code sign-in opens in Terminal and schedules use crontab instead of
  Windows Task Scheduler. Linux works the same way as macOS but is less tested.

## Repository

| Path | What |
|---|---|
| `src/Autopilot.Cli` | the `autopilot` dotnet tool |
| `src/Autopilot.Core` | pipeline, merge gate, tool policy, config, local modules, evals |
| `src/Autopilot.ClaudeCode` | the Claude Code runner and the PreToolUse hook |
| `src/Autopilot.AzureDevOps` | work items, triage tags and comments, draft pull requests, doctor checks |
| `src/Autopilot.Web` | the local web UI (`autopilot ui`): minimal API and static pages |
| `src/Autopilot.Diagnostics` | read-only MCP server over JSON Lines logs |
| `tests/` | unit and integration tests for each project |
| `examples/library-catalogue` | a small .NET API with seeded defects, tasks, telemetry and eval cases |
| `docs/` | design, gate rules, evals, setup guides, roadmap |

Design and decisions: [DESIGN.md](DESIGN.md), [DECISIONS.md](DECISIONS.md).
Rules for building roles, prompts and skills (code first, the model only for judgement):
[docs/RULES.md](docs/RULES.md).
What comes next: [docs/ROADMAP.md](docs/ROADMAP.md).

## Licence

MIT, see [LICENSE](LICENSE).
