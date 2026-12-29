# Contributing

Thanks for helping. This page is short on purpose.

## Workflow

1. Open an issue first for anything bigger than a small fix (use the templates).
2. Branch from `main`: `feat/<topic>`, `fix/<topic>`, `docs/<topic>`.
3. Keep a change focused: one idea per pull request.
4. Run `dotnet build` and `dotnet test` before you push. While you work, `dotnet test --filter "Category!=E2E"`
   leaves out the slow end-to-end classes; run everything before you push, because pull request checks run the fast tests (`Category!=E2E`, on Ubuntu) and the full suite runs once a day on `main` (ADR 0164, 0266). Tests
   follow [docs/TESTING.md](docs/TESTING.md): they never assert elapsed time and never wait on a sleep.
   Every test project gets a temporary `AUTOPILOT_WORKSPACE` (`tests/Shared/TestWorkspaceIsolation.cs`), so tests never open
   the workspace in your user profile (ADR 0100). When you run the CLI from a branch by hand, set `AUTOPILOT_WORKSPACE` to a
   temporary folder too.
5. Open a pull request; the template asks for what changed, why, and how you checked it.

Pull requests are squash-merged, so the **pull request title** becomes the commit on `main`
and must follow the commit format below. A title may start with the Autopilot task id, as the pool's own
commits and pull requests do in the `id-conventional` style: `#784 fix(gate): keep the last green run`.

## Code map

| Project | What it holds |
|---|---|
| `src/Autopilot.Cli` | the `autopilot` dotnet tool: commands in `Commands/`, hosts for the built-in automations |
| `src/Autopilot.Core` | the product: pipeline, pool, merge gate, config, workspace, local modules (folders below) |
| `src/Autopilot.ClaudeCode` | the Claude Code runner and the PreToolUse hook |
| `src/Autopilot.AzureDevOps` | work items, triage tags and comments, draft pull requests, doctor checks |
| `src/Autopilot.Web` | the local web UI (`autopilot ui`): a minimal API (`Endpoints.cs`) and the static pages in `wwwroot/` |
| `src/Autopilot.Diagnostics` | read-only MCP server over JSON Lines logs |
| `tests/Autopilot.AzureDevOps.Tests` | tests of `Autopilot.AzureDevOps` |
| `tests/Autopilot.ClaudeCode.Tests` | tests of `Autopilot.ClaudeCode` |
| `tests/Autopilot.Cli.Tests` | tests of `Autopilot.Cli`: commands and end-to-end runs |
| `tests/Autopilot.Core.Tests` | tests of `Autopilot.Core`, including the `Conventions` tests |
| `tests/Autopilot.Diagnostics.Tests` | tests of `Autopilot.Diagnostics` |
| `tests/Autopilot.Web.Tests` | tests of `Autopilot.Web` |
| `tests/Shared` | helpers compiled into every test project above (for example `TestWorkspaceIsolation.cs`) |

Folders directly under `src/Autopilot.Core`:

| Folder | What it holds |
|---|---|
| `AgentUser` | the plan for a separate local agent user |
| `Analysis` | the stack and settings detected from a project folder |
| `Config` | `autopilot.json` types and `ConfigLoader` |
| `Diagnostics` | the diagnostics MCP server's core |
| `Diff` | the system diff page, line comments, unified diff parsing |
| `Evals` | eval cases, runs, baselines and reports |
| `Facts` | `GateFactsCollector`: build and test facts of a checkout |
| `Feedback` | feedback reports and their store |
| `Gate` | `MergeGate` and its rules, scope and approval tiers |
| `Git` | `GitClient`, in-process reads, naming templates |
| `Impact` | the reference graph |
| `Intake` | GitHub, Azure DevOps and HTTP task intake |
| `Investigate` | read-only investigation of a task that is a question |
| `Jobs` | background jobs and their logs |
| `Knowledge` | the knowledge base, proposals and the project skill |
| `Local` | the local publisher, local work item source and project paths |
| `Mcp` | MCP server access for agents |
| `Models` | known models and how a role's model is resolved |
| `Net` | `OutboundHostGuard` (secrets go to their own host only) |
| `Notifications` | webhook notifications |
| `Onboarding` | the add-a-project analysis and auto setup |
| `Paths` | glob matching and path comparison |
| `Pipeline` | `AutopilotPipeline` (triage, implement, review, gate) and run checkpoints |
| `Policy` | the tool policy that checks every agent tool call |
| `Pool` | `PoolRunner`, the pool master, integration, parked-task handling |
| `Process` | starting child processes (`ProcessRunner`, `ShellRunner`) |
| `Prompts` | prompt text, output schemas and the output parser |
| `PullRequests` | publishing drafts, GitHub pull requests, CI checks, auto-merge |
| `Redaction` | `SecretRedactor` |
| `Research` | research tasks and their approved folders |
| `Review` | review findings, rounds and outcomes |
| `Roles` | the knowledge keeper and project skill runners |
| `Runs` | stored runs, agent steps, the run state machine |
| `Scheduling` | prompt schedules (Automations) |
| `SelfUpdate` | the pool moving itself to a newer build |
| `Settings` | project settings service |
| `Spec` | the Spec step's plan and prompt |
| `Sync` | task events pushed to other systems, tracker write-back |
| `Tasks` | local tasks, triage answers, acceptance tests, verify checks |
| `Tools` | tool connectors and their audit |
| `Triage` | re-triage of stale triage |
| `Updates` | version checks and updating the tool |
| `Workspace` | the workspace SQLite database, migrations, the project registry |

## The path of one task

1. **Intake.** `GitHubIntakeService` (imports issues as local tasks), run on a timer by `GithubIntakeAutomation`;
   `AdoIntakeAutomation` does the same for Azure DevOps. All in `Intake/`.
2. **Triage.** `AutopilotPipeline.TriageAsync` (`Pipeline/AutopilotPipeline.Triage.cs`) decides `agent-ready` or
   `needs-human`. In the pool it runs as the triage step.
3. **Pool.** `PoolRunner.RunAsync` (`Pool/PoolRunner.cs`) picks tasks and gives each a slot; the steps of one task
   (research, triage, build, merge) are in `Pool/Steps/`.
4. **Pipeline.** The build step calls `AutopilotPipeline.ImplementAsync`: worktree, implementer, review rounds.
5. **Gate.** `GateFactsCollector` (`Facts/`) builds and tests clean checkouts; `MergeGate.Evaluate` (`Gate/`) turns the
   facts and the evidence into a decision. It is code, with no agent.
6. **Publish.** `IPublisher` (`Contracts.cs`) is implemented by `LocalPublisher` (`Local/`) and `GitHubPublisher`
   (`PullRequests/`); `DraftPublishing` publishes drafts the local publisher made. After the gate, the pool merges the
   task into the integration branch with `IntegrationService` (`Pool/`).

## UI changes

UI changes follow the action rules in [docs/knowledge/ui/actions.md](docs/knowledge/ui/actions.md).

## Integration and pool branches

Never check out an integration or pool branch (`integration/...`) in a folder of your own. Git then refuses to let
the pool move the branch, and a task that already passed the gate waits at its merge step (ADR 0051). `autopilot
doctor` and the start of `autopilot pool run` report such a folder. For a manual merge use a detached worktree and
move the branch from it:

```
git worktree add --detach <folder> <branch>
# merge and check in <folder>, then:
git push . HEAD:<branch>
```

## Code rules

A change that sets a new rule for the code adds it here, with the reason.

- **A file has at most 400 lines.** This holds for `.cs`, `.js` and `.css` files under `src/`. Divide a longer file by
  subject into units with their own names, not into more parts of one partial class. Why: a short file can be
  reviewed, and parallel tasks conflict less. The convention test `SourceFileLengthTests` lists today's longer files;
  the list only shrinks, so remove a file from it in the pull request that divides it, and never add one.
- **A comment says why.** Write what the code cannot show: the reason, the limit, the trap. Do not repeat what the line
  does. Why: a reader has the code, but not the thinking behind it.
- **A task number is never the only explanation.** Do not write `(task 1189)` or `before #582` in a comment; say what
  the code does and why. A reference to an ADR or a `D-` entry is fine. Why: the task list is not in the repository,
  so a bare number tells a reader nothing.
- **No empty `catch` without a reason.** A `catch` that ignores the error has one comment line that says why ignoring
  it is right. Why: a reader cannot tell a chosen silence from a forgotten one.
- **Core is divided by subject, with no controllers.** Autopilot is a command-line tool with a local web page. A
  command (`Autopilot.Cli`) or a route (`Autopilot.Web`) calls an operation in Core or Web. Why: both front ends need
  the same logic, and a controller layer would add a third.
- **The web API is a minimal API** (`Endpoints.cs`, ADR 0019). Why: no controller classes; `Endpoints.cs` lists the routes by calling one static `*Routes` class per subject (`TaskRoutes`, `KnowledgeRoutes`, `RunRoutes` and so on), and keeps the pool routes.
- **The look lives in `app.css`: no static inline styles in `wwwroot/js`, no colours outside token definitions.** A
  script gives an element a class; it sets `style:` only for a computed value (a progress width, `--depth`, a drag
  offset, `flex:${n}`). A colour in `app.css` is a custom property in the `:root`, auto-dark and explicit-dark blocks,
  and rules use `var(--...)`. Why: a constant style or colour in a script or a rule skips the tokens, so one theme or one
  value changes and the other copies stay behind. The convention test `StyleConventionTests` fails on a new one; its
  two lists (with a reason per entry) only shrink.
- **Time comes from `TimeProvider`.** Code that needs the time takes the one its class has, or `TimeProvider.System`
  (`GetUtcNow`, `GetLocalNow` for local time), and tests pass `TestClock.At(...)`. Where a time is compared with a file
  time stamp, the real clock stays. Why: tests never wait or assert elapsed time ([docs/TESTING.md](docs/TESTING.md)).
  The convention test `ClockConventionTests` fails and names a file that reads `DateTime.UtcNow`, `DateTimeOffset.UtcNow`
  or `.Now` directly; its exception list (with a reason per file) only shrinks.
- **Programs start through `ProcessStarter` (or `ProcessRunner`).** Do not write `Process.Start` or `new Process` in
  another file; prepare the `ProcessStartInfo` (timeout, redirection, encoding, environment stay with the caller) and
  call `Autopilot.Core.Process.ProcessStarter.Start`. Why: a change to how programs start is made in one place. The
  convention test `ProcessStartConventionTests` fails and names a file that starts one directly; its exception list
  (with a reason per file) only shrinks.
- **The workspace database is SQLite, with hand-written, forward-only migrations** in `Workspace/Migrations/` (ADR 0201).
  Why: users keep their workspaces and skip versions, so a released migration is never edited ("Release checklist").
- **Request bodies of routes are records named `...Body`** (`AnswerBody`, `TaskBody`). Why: one clear shape per route.
- **A one-line guard needs no braces**: `if (x is null) return;`. Longer bodies use braces.
- **The web pages are plain ES modules with no build step**, embedded in the assembly, in English only today, with a
  light and a dark theme. Why: nothing to install or build to change a page.
- **`AutopilotPipeline` and `PoolRunner` are partial classes today.** New behaviour goes into a class of its own, not a
  new partial file. Why: the two classes are already too large to read.
- **The namespace `Autopilot.Core.Process` hides `System.Diagnostics.Process`.** Write
  `System.Diagnostics.Process` in full where you need that type.

## Architecture decision records

A change that alters the architecture, a public setting contract, a security rule or an integration needs an
ADR in the same pull request. Copy [docs/adr/template.md](docs/adr/template.md), get the number from `autopilot adr next --project <key>` (for a `D-` entry in
`DECISIONS.md`: `--kind decision`; never guess one). Do not add a row to a list in
[docs/adr/README.md](docs/adr/README.md): it has none (ADR 0234). An ADR is never edited after it is accepted,
except its status; to change a decision, write a new ADR that supersedes it. In the pool, two tasks can pick the
same number; the pool then gives the later record the next free number itself, after a merge (ADR 0053) and when the draft is published (ADR 0199). Outside the pool, take
a new number when the base branch got yours first.

## Commit format

[Conventional Commits](https://www.conventionalcommits.org/), in English:

```
[#<task id> ]<type>(<scope>): <subject>

<body: what and why, wrapped at 72 columns>

<footer: Closes #123, BREAKING CHANGE: ...>
```

- **task id** (optional): `#` and the Autopilot task number, then a space; the pool writes it in the
  `id-conventional` style. No other text may come before the type.
- **type**: `feat`, `fix`, `docs`, `refactor`, `test`, `perf`, `build`, `ci`, `chore`.
- **scope** (optional): `core`, `cli`, `ui`, `azure-devops`, `claude-code`, `diagnostics`,
  `workspace`, `docs`.
- **subject**: imperative mood ("add", not "added"), lower case, no final full stop,
  at most 72 characters.
- **body**: explain why the change is needed and what it does, not how the code reads.
- Mark a breaking change with `!` after the scope (`feat(cli)!: ...`) and a
  `BREAKING CHANGE:` footer.

Examples:

```
feat(workspace): add a SQLite project registry
fix(cli): stop pool run when the claude process fails to start
docs: describe the Azure DevOps service principal setup
```

Enable the local check once per clone:

```powershell
git config core.hooksPath .githooks
git config commit.template .gitmessage
```

## Rules for every commit

- No secrets, tokens, internal hostnames, customer or employer names, in code, docs,
  tests or messages.
- Commit with a personal address you are happy to show publicly.
- No generated-by or co-author trailers for tools.

## Release checklist

A push to `main` publishes nothing. Once a day `release.yml` runs the full test suite on `main` on Windows, Ubuntu and
macOS, and only when all three are green it publishes the tested commit to NuGet.org as the next patch version, with a
GitHub release (the one exception: a release marked "not tested on macOS" when GitHub gave macOS no machine two days in a
row, [ADR 0294](docs/adr/0294-a-release-may-go-out-without-macos-when-github-gives-no-machine-two-days-in-a-row.md)); with no new commit since the last release nothing is published (ADR 0266). "Run workflow" on `main`
starts the same run by hand. A minor or major version is a tag `vX.Y.0` pushed by hand; it runs the same tests first.
Before such a tag is pushed, a person runs `autopilot eval` and commits the report as `docs/eval-results/<version>.md`
(steps and why: [docs/EVALS.md](docs/EVALS.md), "Release checklist: results file"). Agents never run it: it is paid.

Which number goes up (ADR 0205, "when to bump"):

- Major: updating asks something of the user (a command, flag, setting or route removed or renamed without a working
  fallback, a workspace or settings format without an automatic migration, a default that changes how an existing
  project behaves). Mark it `!` and `BREAKING CHANGE:`.
- Minor: a set of new user-visible abilities (`feat` commits that add a command, page, pipeline step or integration).
  Proposed with the list of `feat` commits since the last minor, tagged after the owner's yes and the eval report.
- Patch: everything else, published by the daily run.

Users keep their own workspaces and may skip versions, so every release opens a workspace of any earlier release
(details in ADR 0205):

- Workspace database migrations are automatic and forward only; a released migration is never edited or removed.
- Additive migrations may ship in a patch. A destructive one goes in two steps: add the new shape and read both, remove
  the old one in a later minor at the earliest; dropping data a user may need is a major.
- A new setting is optional with a default; a renamed one keeps reading the old name for at least one minor.
- Each migration has a test that migrates a database of the previous released version.
- Testing rule: never assert the current migration or schema number as a literal (`Assert.Equal(44, Ws.LatestVersion)`).
  Compare with `LatestVersion` or the highest migration in the list; a lower bound (`>=`) is fine. A new migration then
  changes no existing assertion.

## Flaky tests

A test that fails on a loaded computer and passes alone is a bug of the test, or a race in the product. Do not raise a
timeout, add a retry or add a delay: wait for the state the test checks. Patterns found and fixed in earlier work
(`docs/knowledge/testing/why-tests-were-unstable.md`; the run counts of task 1153 are in
`docs/knowledge/testing/flaky-candidates-1153.md`):

- **Fixed delay or a fixed number of wait turns as a sync point.** Poll for the condition itself, with a generous
  limit that is only a safety net.
- **Elapsed-time or wall-clock limits** (page load, regex, stream read). Assert the result, not how long it took.
- **Shared process state:** `PATH`, the current directory and environment variables. Give the child process its own
  environment, never change the test process's.
- **Shared folders, ports and files.** Use a fresh temp folder and port 0 per test.
- **Open SQLite files.** Clear the connection pool (`SqliteConnection.ClearAllPools()`) before deleting a database.
- **Background threads.** Wait for the thread's last effect (an event, a stored row) before asserting, never for
  "enough time".
- **A fake that tells tasks apart by a substring of the prompt.** Use an id the task owns (a `Paths:` line).
- **Culture and time zone.** Pass `CultureInfo.InvariantCulture` and UTC explicitly.
- **File time stamps.** `copy` keeps the old time; write the file fresh when a test compares times.

Find out whether a test is flaky before changing it: build, then run the class many times with three runs at once,
`node tests/tools/repeat-test.js <test project folder> <class or test name> 20 3` (it uses `dotnet test --no-build`).
Show a test stable with 20 or more green runs and a fix with 30.

## Daily tests

Pull requests and pushes to `main` build (Windows and Ubuntu) and Ubuntu runs the fast tests, `Category!=E2E` (ADR 0164).
The full test suite runs once a day (schedule 02:00 UTC, GitHub often starts it hours later) on `main` on Windows, Ubuntu
and macOS, in the "Release" workflow (`release.yml`). "Run workflow" starts it by hand; on a branch other than `main` it
only tests. Results are on the Actions tab (jobs `test (...)`; the TRX files are attached to the run for 14 days).

When a scheduled run failed only because GitHub gave the macOS job no machine, or lost it, the workflow `Restart macOS`
(`restart-macos.yml`) starts that job again, at most twice and not later than 6 hours after the run began. Red tests, a
failed build and a run that a person cancelled are never started again. A machine counts as lost only while the `Test`
step has no result: one lost after the tests, or before GitHub listed that step, is not restarted. The
`release-cancelled` issue names how many restarts were tried ([ADR 0318](docs/adr/0318-a-macos-job-without-a-machine-is-started-again-by-a-second-workflow.md)).

A run of `main` or of a version tag that neither published nor had nothing new to publish opens one issue labelled
`bug`, `urgent` and one of `tests-red` (a test job failed; with the failing test names per system),
`release-cancelled` (a job was cancelled, timed out, got no runner or lost it) or `publish-failed` (the tests passed, publishing failed), with
the run link and the commit. Later runs with the same result comment on it; when a merged pull request that references
the issue did not help, it is closed and a new one is opened. A later good run on `main` closes it. The GitHub intake
imports the issue like any other bug, so it becomes a task; the `urgent` label does not move that task to the front of
the pool by itself, so move it by hand (`autopilot pool move`). The reasons and the exact rules are in
[ADR 0266](docs/adr/0266-the-full-tests-run-once-a-day-and-only-a-green-commit-is-published.md).

## Issues

Use the templates: a bug needs steps, expected and actual behaviour, and the version.
A feature request needs the problem first, then the idea.
