# Safety and limits

What keeps the agent in bounds, what survives a restart, and the current limits. The short version is in the [README](../README.md).

## What keeps the agent in bounds

Triage reads each task (and, if configured, the application's logs through the read-only MCP server)
and answers in a fixed JSON schema. A separate git worktree per task keeps the project folder clean.
The reviewer sees only the task and the diff. The gate collects its own facts in C#: the diff, a build
and test run on clean checkouts of the base and the branch, test counts from TRX files, the evidence
chain. It passes or rejects with every reason listed. See [GATE.md](GATE.md) and
[SPEC.md](SPEC.md).

## Limits are enforced, not requested

Every tool call the agent makes goes through a PreToolUse hook written in C#
(`src/Autopilot.Core/Policy/ToolPolicyEvaluator.cs`). It fails closed and denies:

- writes outside the configured source and test folders, and any write to
  `.autopilot/` (the tool's own settings) or to risk paths such as project files,
  package files, settings and auth code;
- any path outside the worktree, inside `.git`, or through a link;
- shell commands not on the role's short list, command chaining, redirection,
  variables, and options that write or read elsewhere (also abbreviated, and dotnet's
  `-p Name=value` property form);
- anything that makes bash pass other words than the ones the hook checked: quotes, the
  backslash escape, braces, brackets and parentheses, a word that starts with `#` (a comment) or
  `@` (a response file with more arguments), blanks other than a space or a tab, and a `*` or `?`
  glob unless the word starts with a letter or a digit and no globbed part starts with `.`
  (so `git branch --list feat/*` works, `-*` does not). An absolute path is refused also as a
  value after `=` or `,` (`--results-directory=/x`);
- tools without a policy (web access, subagents, other shells), and calls past the
  role's limit.

The agent and the build and test runs get a clean environment without your tokens. Build, test and gate commands also get a
per-run fake profile folder instead of your own (`USERPROFILE`, `HOME`, `APPDATA`, `LOCALAPPDATA`), so code the agent wrote
does not find your stored sign-ins by the usual variables; Claude Code keeps its real profile ([ADR 0187](adr/0187-test-and-gate-children-get-a-fake-profile-and-agents-do-not-read-secret-files.md)).
Read and Grep do not open `.env`, `.env.*` or `appsettings.*.json` in the worktree unless `secretFilesReadable` names them.
This is not an operating-system boundary; `autopilot doctor` warns while `sandbox.runAs` is not set.
Claude Code runs with its user, project and local settings switched off, so personal
hooks and permissions do not leak into agent runs.

## Survives a restart

A pool that is stopped (Ctrl+C, a killed process, a reboot) goes on with its tasks instead of starting
them again. What is kept and what is repeated, per stage: [POOL.md](POOL.md#restarting-the-pool-or-the-site).

- **The pool process dies or the machine restarts.** A running pool writes a heartbeat every 30 seconds. A
  run whose process is gone, or with no heartbeat for 3 minutes and no live process, is dead: the next pool run, `autopilot pool
  status` or the Pool page frees its slots and locks, commits the edits the agent had not committed, removes
  the worktree and keeps the branch as `<branch>-attempt-N` (`RunLeftovers`)
  ([POOL.md](POOL.md#a-run-that-died), [D-059](../DECISIONS.md)). A live process with an old heartbeat is shown,
  not recovered: a person stops it ([ADR 0263](adr/0263-a-live-process-with-an-old-heartbeat-counts-as-alive.md)). With `pool.retry.continue` (on by
  default) the next attempt continues from the checkpoint (`checkpoint.json` in the task's run folder): finished
  steps are skipped when the kept branch is at the head they finished on, and an interrupted implementer run is
  resumed in its conversation ([D-059](../DECISIONS.md), [D-065](../DECISIONS.md)). A restart uses no retry.
- **The subscription usage limit is hit.** The pool pauses until the reset time shown in the message, the
  task keeps its place in the queue and no retry is used. An unattended run installs an operating system job
  that starts the pool again at the first minute after the reset and removes itself afterwards
  ([POOL.md](POOL.md), [D-041](../DECISIONS.md), [D-062](../DECISIONS.md), [D-063](../DECISIONS.md)). The job
  runs only while you are signed in to the computer.
- **An agent runs out of its `timeoutMinutes`.** The pipeline commits what the run had done as "not
  finished", and the next attempt continues it. The first timeout of a task is not a failure
  ([POOL.md](POOL.md#limits-protect-they-do-not-stop-work-task-637)).
- **A task may run again (at least once), finished work is not lost.** After a stop the unfinished part of a step
  is done again, and a repeated agent run counts against `budget.maxAgentRuns`
  ([POOL.md](POOL.md#restarting-the-pool-or-the-site)).
- **What does not survive.** The red-test step starts again from a clean start; the checkpoint is ignored when
  the task text changed, when a conflict between the base and the kept branch stays unresolved, or with
  `pool.retry.continue: false`. No agent or test process is left behind
  ([ADR 0190](adr/0190-a-pool-run-owns-its-agent-and-gate-processes.md)): every agent and every build or test command of a pool
  run starts inside a containment the pool owns. On Windows it is a Job Object that ends with the pool process. On
  macOS and Linux each child has its own process group; Stop and Pause now end the groups, and after a killed pool the
  next pool start ends the recorded groups of the dead run, by id, never by name. Until that next start the processes
  of a killed pool still run there, and a process that leaves its group itself is not reached
  ([POOL.md](POOL.md#restarting-the-pool-or-the-site), [D-065](../DECISIONS.md)).

## Requirements and current limits

- .NET 10 SDK, git, Claude Code signed in with a Claude subscription. API keys are not used.
- The gate counts tests from report files: TRX for `dotnet test`, and JUnit XML or Jest/Vitest JSON for other runners
  ([GATE.md](GATE.md#facts-the-gate-collects)). A Jest or Vitest run is counted through its JUnit report, so a test removed on the
  branch is a count drop as for .NET. The implementer's default commands and the affected-test selection are .NET-first,
  so a Python or JavaScript project sets its own commands and `gate.testReport`.
- The hook controls the agent's tools, but code the agent writes runs during build and
  test with your user's rights. Use a machine or OS user without access to secrets you
  care about. A container or separate OS user sandbox is an open idea (see [ROADMAP.md](ROADMAP.md)).
- Supported on Windows and macOS. CI builds pull requests on Windows and Linux; the test suite runs
  there every night on main on all three systems (D-124), so day-to-day testing is on Windows.
  On macOS the Claude Code sign-in opens in Terminal and schedules use crontab instead of
  Windows Task Scheduler. Linux works the same way as macOS but is less tested.
