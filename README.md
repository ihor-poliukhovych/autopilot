# Autopilot

[![Build and test](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml/badge.svg)](https://github.com/ihor-poliukhovych/autopilot/actions/workflows/build.yml)

**A backlog of tasks in, reviewed and gated changes out. A person merges.**

Autopilot runs Claude Code agents over a project's backlog: it sorts the tasks, writes a spec,
implements each one in its own git worktree, has a second agent review it and checks it with a
merge gate written in C#. A person keeps the final say on every merge.

It is a local .NET tool with a local web UI. Everything around the agent (what it may touch, how its
work is checked, how we know it got better) is ordinary code with tests, not a prompt.

![Autopilot: the Tasks page with a task open, dark theme](docs/images/readme-task-dark.png)

Every task goes through the same steps: Intake, Spec, Build, Gate, Merge, Verify, Done. The steps, the
pages of the UI (Inbox, Tasks, Pipeline, Pool, Automations, Knowledge, Settings) and the default models are in
[docs/OVERVIEW.md](docs/OVERVIEW.md).

## Try it in 5 minutes

**You need** the .NET 10 SDK, git and Claude Code signed in with a Claude subscription (API keys are not used).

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
Updating: `autopilot update`, see [docs/UPDATE.md](docs/UPDATE.md#upgrading).

Supported on Windows and macOS. CI builds pull requests on Windows and Linux; the test suite runs
there every night on main on all three systems (D-124), so day-to-day testing is on Windows. The gate counts
tests through `dotnet test`, so target projects are .NET for now. More: [docs/SAFETY.md](docs/SAFETY.md#requirements-and-current-limits).

## The safety promise

- **A person merges.** The best outcome the agent can reach is a draft pull request; the final pull request
  into the base branch is merged by a person only.
- **The gate is code.** It builds and tests clean checkouts, counts the tests and checks the rules in C#, not
  in a prompt. See [docs/GATE.md](docs/GATE.md).
- **Limits are enforced, not requested.** A hook written in C# denies writes and commands outside the role's
  list. See [docs/SAFETY.md](docs/SAFETY.md). A pool that is stopped goes on with its tasks, see
  [what survives a restart](docs/SAFETY.md#survives-a-restart).

## Autopilot mode

A switch in the UI header, **off by default**. When it is on, the pool master answers the questions that
normally wait for a person, except the categories in `pool.master.stayHuman` (default: secrets, paid). Each
answer is listed with Undo. It never merges: merging always stays with a person. Details:
[docs/OVERVIEW.md](docs/OVERVIEW.md#autopilot-mode).

## For agents using this repository

If you are an AI agent (Claude Code or any other) and someone gave you this repository or its link,
your job is almost always to **use** Autopilot, not to change it.

- **Use the CLI and the MCP tools.** Everything a user does (add a project, add tasks, run the pool,
  read reports) is an `autopilot` command from the [command list](docs/COMMANDS.md#command-list), the local web
  UI (`autopilot ui`), or a tool of the [MCP server](docs/MCP.md#the-mcp-server).
- **Do not edit Autopilot's source to get something done.** No patches to `src/`, no local forks to
  work around a problem.
- **If something is missing or broken, report it as a GitHub issue** in
  [ihor-poliukhovych/autopilot](https://github.com/ihor-poliukhovych/autopilot/issues), as described in
  [Reporting a problem or an idea](docs/REPORTING.md#reporting-a-problem-or-an-idea). Tell the user what you
  reported and carry on with what works.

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

## More

| Topic | Where |
|---|---|
| Steps, pages, models, repository layout | [docs/OVERVIEW.md](docs/OVERVIEW.md) |
| Every command | [docs/COMMANDS.md](docs/COMMANDS.md), long form in [docs/CLI.md](docs/CLI.md) |
| The web UI and its screenshots | [docs/UI.md](docs/UI.md#screenshots-of-the-pages) |
| Merge gate, bounds, restarts, limits | [docs/GATE.md](docs/GATE.md), [docs/SAFETY.md](docs/SAFETY.md) |
| Pool, settings and a configuration example | [docs/POOL.md](docs/POOL.md#a-configuration-example) |
| MCP servers | [docs/MCP.md](docs/MCP.md), [docs/AZURE-DEVOPS-MCP.md](docs/AZURE-DEVOPS-MCP.md) |
| Evaluation and its results | [docs/EVALS.md](docs/EVALS.md#results-on-the-example-project) |
| Reporting a problem or an idea | [docs/REPORTING.md](docs/REPORTING.md) |
| Decisions and rules | [DECISIONS.md](DECISIONS.md), [docs/adr](docs/adr/README.md), [docs/RULES.md](docs/RULES.md) |
| What comes next | [docs/ROADMAP.md](docs/ROADMAP.md) |

The first design, [DESIGN.md](DESIGN.md), is kept as history.

## Licence

MIT, see [LICENSE](LICENSE).
