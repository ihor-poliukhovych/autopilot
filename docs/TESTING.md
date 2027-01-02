# Testing rules

These rules keep the suite stable on a computer that runs several agents, each with its own test run.
The reasons are in [why tests were unstable](knowledge/testing/why-tests-were-unstable.md).

## Names and fakes

- **A test name is a sentence** that says what happens, with underscores for spaces:
  `Two_adrs_of_the_task_get_two_free_numbers`.
- **Fakes are written by hand.** The suite uses no mocking library: a fake is a small class in the test project that
  implements the interface.

## Time

- **A test never asserts elapsed time.** No `Stopwatch` limit and no "finished in under N ms": a busy computer is
  not a bug. When speed matters, assert the work done (calls made, items read).
- **A test never waits on a sleep.** No `Thread.Sleep` and no `Task.Delay` to give the code under test time to do
  something, and no time budget that a pass depends on.
- Code that reads the time takes a `TimeProvider`. The test passes `TestClock.At(...)` (a `FakeTimeProvider`) and
  moves it with `Advance`.

To wait, use the shared helper in `tests/Shared/TestWait.cs` (namespace `Autopilot.TestSupport`, compiled into every
test project). Do not write a wait loop in a test class.

| To wait for | Use |
|---|---|
| a signal that a test or a fake completes | `Wait.ForAsync(task, what)` |
| several things that must run at the same time | `Meeting` |
| a state, when the code under test has no signal | `Wait.UntilAsync(condition, what)`, also for an awaited condition |
| code that waits on its `TimeProvider` | `Wait.UntilAsync(condition, what, clock, step)` |

The helper pauses briefly between two looks at a condition and gives up after three minutes with the text of
`what`. Neither decides a result: the first keeps a waiting test off the processor, the second turns a hang into a
clear failure.

**To show that something does not happen**, wait for a signal that the code had its chance and passed, then assert.
For the pool's background triage that signal is `PoolRunOptions.TriageAheadIdle`, used through `IdleTurns` in the
Core tests. A waiting slot in the pool status says the same for a task the pool did not start.

## Pauses that remain

A test never needs a pause to pass. These pauses are in the suite on purpose; do not add another without the same
reason, and say it in a comment. `TestConventionTests` asks for that comment as `// pause-allowed: <reason>`.

- A fake that stays slow so that a bug has time to show: the test passes whatever the length is, and a longer or
  shorter pause only changes how likely a broken product is caught. `PoolAnswerAheadTests` (one answer at a time),
  `RestartContinuationTests` (a cancelled pool waits for its tasks to save) and the `ping` in the build of
  `GateFactsCollectorTests` (two gates meet on one base).
- A fake agent that works until it is cancelled (`Timeout.InfiniteTimeSpan`).
- A retry while a temporary folder is deleted: Windows lets go of files a moment after a process ends.

## Shared process state

A test class that changes PATH (`FakeDotnetOnPath`), an environment variable or the current folder is in the
`ProcessState` collection (`[Collection(ProcessStateCollection.Name)]`), which runs with no other test of its test
host, and it restores the value.

A fake that stands in for a program writes new files. On Windows `copy` keeps the source file's time stamp, and code
that reads only files written during a run then ignores the copy: write with `type source > target`.

The Core, Web and CLI test projects keep SQLite journals in memory (`SqliteJournal.InMemory`, set in
`TestDatabases.cs`): on Windows the antivirus scans every journal file a write leaves behind (D-099). Product code
never sets it.

SQLite keeps connections in a pool, which keeps `autopilot.db` open. Call `SqliteConnection.ClearAllPools()` before
a test deletes a folder that holds a database.

Find files of the repository by walking up from the test's folder (`KnowledgePageTests.Find`), not by cutting the
path at a folder name: a clone's own path may contain that name.

## CPU-bound tests

A test of work that the product itself limits by time (the regex match timeout of the secret redactor) is in the
`RunsAlone` collection, and its input is no larger than the check needs. Other programs on the computer can still
slow it down.

## Temporary files

Every test host has a temp folder of its own, `<temp>/autopilot-tests/h-<process id>-<random>`. A module initializer
(`tests/Shared/TestWorkspaceIsolation.cs`) makes it before any test code runs and sets `TMPDIR` (on Windows `TMP` and
`TEMP`), so `Path.GetTempPath()` in a test and the temp folder of its child processes are inside it. A test needs no
code for this, and `Path.Combine(Path.GetTempPath(), "autopilot-tests", ...)` stays as it is.

- **The end of a run** deletes the folder after the last test (`TestHostFramework`), whatever the tests left in it. A test
  class still deletes what it makes: a run creates thousands of folders, and without that they would all stay until its end.
- **A stopped run** leaves its folder, and the next test host deletes it. A host holds a lock on `h-....lock` while it
  runs, and only a folder whose lock is free is deleted, so runs in other worktrees are safe (`OwnedHostFolder`). Only
  names of exactly that form are deleted, and nothing when `autopilot-tests` is a link.
- **Folders of older builds** (`autopilot-tests/templates-<process id>-...`, `autopilot-tasks-<process id>-...`) have no
  lock. They are deleted when no process with that id runs; one whose id is in use again stays. All other old folders stay.
- **Shared on purpose:** `NUGET_SCRATCH` points at NuGet's normal scratch folder, because the locks of the user's package
  cache are in it.
- **Not covered:** a child process that the product starts with a clean environment gets no `TMPDIR` on Linux
  (`ChildEnvironment`), so it writes to the system's temp folder.
- **Keep names short.** A socket path ends at 107 characters on Linux and at about 103 on macOS, and many Windows programs
  stop at 259.
- **A server that outlives the run** loses its temp folder. A test that builds a real project switches off the MSBuild
  node reuse and the shared compiler, as the gate does.

## Parallel runs

`tests/xunit.runner.json`, copied into every test project, limits each test host to four threads
(`maxParallelThreads`). `dotnet test` of the solution can still run several test hosts at once. On a busy computer
`dotnet test Autopilot.slnx -m:1` runs the projects one at a time.

## End-to-end tests

A test class that runs the whole pipeline, a pool run or an eval run against a real repository has
`[Trait("Category", "E2E")]`. These classes start dozens of `git` processes per test and take about three quarters
of the CLI test time.

| Run | Command |
|---|---|
| Local, while you work | `dotnet test Autopilot.slnx --filter "Category!=E2E"` |
| Before you push | `dotnet test Autopilot.slnx` |

The filter only chooses what a local run includes: no test is skipped. GitHub CI builds every pull request on Windows and
Linux, runs this fast subset on Linux (ADR 0164), and runs the full suite once a day on main on Windows and Linux, before anything is published
(ADR 0266), so the full run before a push is what runs the end-to-end classes before the merge. A new class of this kind gets the trait; a fast class does not.

The gate of a pool task does the same when it runs with `gate.scope: affected`: the command for each picked test project
carries `--filter "Category!=E2E"`, and the post-merge check and the pool's final check run everything (ADR 0165).

## Real processes

Prefer an in-memory fake to starting `git`, `dotnet` or `claude`. Tests of the git client, of the gate and of the
command line do start real programs, because the program is what they test; each uses its own temporary folder.

A test that needs a git repository takes it from `TestRepo.CreateAsync`. The first request for a set of files builds
the repository with git in a template folder of the test host; every request copies that folder, so getting a
repository starts no process. Do not run `git init` and a first commit in a test class. Why: starting a process on a
loaded Windows computer takes a quarter of a second or more, and the CLI tests started about 11,000 `git` processes per
run ([test repositories from templates](knowledge/testing/test-repositories-from-templates.md)).

## Repeats

Do not commit repeat tests, loop scripts or diagnostic messages. Run repeats locally and report the pass counts.
