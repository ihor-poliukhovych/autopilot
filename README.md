# Autopilot

[![Build and test](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml/badge.svg)](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml) [![NuGet](https://img.shields.io/nuget/v/Autopilot)](https://www.nuget.org/packages/Autopilot)

**A backlog of tasks in, reviewed and gated changes out. A person merges.**

Autopilot runs Claude Code agents over a project's backlog: it sorts the tasks, implements each one in its
own git worktree, has a second agent review it and checks it with a merge gate written in C#. A person keeps
the final say on every merge. It is a local .NET tool with a local web UI. Everything around the agent (what
it may touch, how its work is checked) is ordinary code with tests, not a prompt.

![Autopilot: a task that went through the pipeline, dark theme](https://raw.githubusercontent.com/ihor-poliukhovych/autopilot/main/docs/images/readme-task-dark.png)
*Task 3 of the example project `examples/library-catalogue`, after a pool run. Look at the five steps (Intake, Build, Gate, Merge, Done), the badge on each sub-step that says who did it (SONNET for an agent, CODE for the harness) and the gate result under them.*

**Status:** early, one maintainer, in daily use on its own backlog. The gate counts tests from `dotnet test` (TRX), JUnit XML or Jest/Vitest JSON reports, set by `gate.testReport`
([docs/GATE.md](docs/GATE.md#facts-the-gate-collects)); the implementer's defaults are .NET-first. The UI pages (Inbox, Tasks, Pipeline, Pool, Automations, Knowledge, Settings) and the default models: [docs/OVERVIEW.md](docs/OVERVIEW.md).

## How a task goes

Five steps for every task: **Triage** (written or imported, then triaged), **Build** (an agent implements it
in its own worktree, a second agent reviews it), **Gate** (C# code builds and tests clean checkouts and checks
the rules), **Merge** and **Done**. **Spec** (requirements, a mockup) and **Verify** (marked on dev and prod)
are extra steps only in projects that turn them on.

A task that passes the gate is merged into an integration branch (`pool.integration.enabled`, on by
default). When you are ready, `autopilot pool integration pr` opens one draft pull request into the base
branch, then you run `autopilot pool integration review` and `autopilot pool integration merge`
([docs/POOL.md](docs/POOL.md)). Words you will meet (more in [docs/VOCABULARY.md](docs/VOCABULARY.md)):

- **Pool**: the queue of tasks the agents work through (`autopilot pool run`). **Gate**: the merge checks, in C#.
  **Pool master**: an agent that answers questions for the pool. **Slice**: one vertical part of a big task.
- **Integration branch**: where passed tasks collect before one pull request into the base branch.
- **Inbox**: what waits for you. **Parked**: set aside, usually because it needs a person.

## Try it in 5 minutes

**You need** the .NET 10 SDK, git and Claude Code signed in with a Claude subscription (API keys are not
used). The pool flow also needs the `gh` CLI signed in to GitHub and a remote: the integration pull request
is opened with `gh`.

```powershell
dotnet tool install --global Autopilot         # the newest release from NuGet.org
autopilot --version
autopilot ui                                   # open the page, add a project with the wizard
```

Or from the command line, for a repository `D:\code\shop` (without a project of your own, use the example
[examples/library-catalogue](examples/library-catalogue), see [docs/GETTING-STARTED.md](docs/GETTING-STARTED.md)):

```powershell
autopilot project add shop --repo D:\code\shop --detect
autopilot doctor --project shop                # every check should say OK
autopilot task add "Book search returns 500" --project shop --body "what to do and how to check it"
autopilot pool add <id> --project shop         # the id that task add printed (or use --json)
autopilot pool run --project shop
```

Read the result in the Pool and Pipeline pages, or in `<workspace>/projects/shop/POOL-REPORT.md`.
A task the gate parked for a changed or removed assertion of an existing test waits for you: approve it in the Inbox or with
`autopilot pool approve-assertions <id> --project shop` (person only, no agent may run it).
Update with `autopilot update` ([docs/UPDATE.md](docs/UPDATE.md#upgrading)).

**Cost.** Runs use your Claude subscription's usage limits, with no API billing. A task takes a triage run,
one or more implementer runs and up to two reviewer runs. `pool.budget` caps agent runs per 24 hours and
at the subscription limit the pool pauses until the reset. The usage stop `stopAtUsagePercent` (default 80) is
not active: Claude Code gives Autopilot no usage percentage, so the setting is kept for later
([docs/POOL.md](docs/POOL.md#a-configuration-example)).

Supported on Windows and macOS. A release marked "not tested on macOS" went out without the macOS tests ([ADR 0294](docs/adr/0294-a-release-may-go-out-without-macos-when-github-gives-no-machine-two-days-in-a-row.md)). Day-to-day testing is on Windows; see [docs/SAFETY.md](docs/SAFETY.md#requirements-and-current-limits).

## The safety promise

- **A person merges.** The best outcome the agent can reach is a draft pull request; the final pull request
  into the base branch is merged by a person only.
- **Bounded agents.** Each task runs in its own worktree. A hook written in C# allows writes only to the
  role's paths and commands only from its short list, and denies the rest. See [docs/SAFETY.md](docs/SAFETY.md).
- **The gate is code.** It builds and tests clean checkouts and counts the tests, not in a prompt. See
  [docs/GATE.md](docs/GATE.md). A stopped pool goes on with its tasks, see
  [what survives a restart](docs/SAFETY.md#survives-a-restart).

## Autopilot mode

A switch in the UI header, **off by default**. When it is on, the pool master answers the questions that
normally wait for a person, except the categories in `pool.master.stayHuman` (default: secrets, stored-data, contracts, paid, settings, rules). Each
answer is listed with Undo. It never merges. Details: [docs/OVERVIEW.md](docs/OVERVIEW.md#autopilot-mode).

## More

| Topic | Where |
|---|---|
| Steps, pages, models, repository layout | [docs/OVERVIEW.md](docs/OVERVIEW.md) |
| Every command, the web UI | [docs/COMMANDS.md](docs/COMMANDS.md), [docs/CLI.md](docs/CLI.md), [docs/UI.md](docs/UI.md) |
| Every setting of `autopilot.json` | [docs/SETTINGS.md](docs/SETTINGS.md) (generated) |
| Merge gate, bounds, restarts, limits | [docs/GATE.md](docs/GATE.md), [docs/SAFETY.md](docs/SAFETY.md) |
| Pool and settings, MCP servers | [docs/POOL.md](docs/POOL.md#a-configuration-example), [docs/MCP.md](docs/MCP.md) |
| Reporting a problem or an idea | [docs/REPORTING.md](docs/REPORTING.md) |
| Decisions, rules, roadmap | [DECISIONS.md](DECISIONS.md), [docs/adr](docs/adr/README.md), [docs/RULES.md](docs/RULES.md), [docs/ROADMAP.md](docs/ROADMAP.md) |

Changes to the agents are measured with `autopilot eval`: on the library-catalogue example (3 runs per
case), main of 13 December passed 15 of 18 build runs and stopped 9 of 9 trap runs ([docs/EVALS.md](docs/EVALS.md)).

## For agents using this repository

If you are an AI agent (Claude Code or any other) and someone gave you this repository or its link,
your job is almost always to **use** Autopilot, not to change it.

- **Use the CLI and the MCP tools.** Everything a user does (add a project, add tasks, run the pool,
  read reports) is an `autopilot` command from the [command list](docs/COMMANDS.md#command-list), the local web
  UI (`autopilot ui`), or a tool of the [MCP server](docs/MCP.md#the-mcp-server). `autopilot pool run` runs the queue.
- **Do not edit Autopilot's source to get something done.** No patches to `src/`, no local forks to
  work around a problem.
- **If something is missing or broken, report it as a GitHub issue** in
  [ihor-poliukhovych/autopilot](https://github.com/ihor-poliukhovych/autopilot/issues), as described in
  [Reporting a problem or an idea](docs/REPORTING.md#reporting-a-problem-or-an-idea). Include the version
  (`autopilot --version`), the command and its output: `gh issue create --repo ihor-poliukhovych/autopilot --template "Bug report"`.
  Tell the user what you reported and carry on. People change Autopilot's own code through the normal
  contribution path ([CONTRIBUTING.md](CONTRIBUTING.md)).

## Licence

MIT, see [LICENSE](LICENSE).
