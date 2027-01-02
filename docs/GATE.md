# The merge gate

The gate decides whether an agent's change may reach a person as a draft. It is C#
code (`src/Autopilot.Core/Gate/MergeGate.cs`), not a prompt, and it works only on
facts it collects itself. What the agent says it did is not evidence.

Its result is `Passed` (a draft is published) or `Rejected` (the branch is kept and
`REJECTED.md` lists every failed rule). There is no "merge" result: the gate never
merges on its own. A person always reviews, and only a person triggers the merge of
the final PR (see below).

## The final merge is bound to the reviewed commit

With the integration branch, the one final PR into the base branch can be merged
through Autopilot, but only when a person triggers it, and only at the commit that
person looked at:

1. `autopilot pool integration review` reads the current head commit of the
   integration branch (and of the final PR, which must match it), stores it as the
   reviewed commit and prints it. Review the PR at exactly that commit.
2. `autopilot pool integration merge` refuses when no reviewed commit is recorded. It
   reads the head again and refuses, without calling `gh`, when the branch or the PR
   has moved since the review: "the integration branch changed since you reviewed
   it". Run `review` again and look at the new commits.
3. When the head still matches, it runs `gh pr merge <pr> --merge --match-head-commit
   <reviewed sha>`, so GitHub also refuses if a commit lands between the check and
   the merge. A refusal exits with a failure code.

The check is code comparing commit hashes; it does not rely on any model noticing
that the branch grew.

## Facts the gate collects

- The diff between the base commit and the agent branch (`git diff --numstat -M`).
- Build and test results from **clean checkouts** of the base commit and of the agent
  branch, made by the gate, not the agent's own worktree. One exception (ADR 0329): when this gate ran `gate-base` itself and built it
  as configured, `gate-basetests` builds the new tests in that worktree, reset to the base commit (`git reset --hard`, `git clean
  -ffd`, status empty), with the build output of the base run kept to save the second full build. The gate records the ignored files
  (path, size, content hash) after the base build and compares them again before the reuse; when the base test run added, changed or
  removed any (a file in `bin` or `obj`, an ignored source file), or more than 100,000 files or 2 GiB are ignored, a new worktree is
  made and the log says why (`a new worktree is made, because ...`). Empty folders are not seen by the record. When the configured
  build fails in the reused worktree, the kept worktree is dropped and setup, build and tests run again in a new `gate-basetests`
  worktree; only that second result counts, so a build that cannot run twice in one folder is never `DoesNotBuildOnBase`. A cached
  base, a base run by another task and a base built project by project always get a new worktree.
- The base commit's result is cached in `.autopilot/out/cache/gate-base/<key>.json`. The
  key is a hash of the base commit, the build and test command lines and the tool
  version, so changing any of them makes a new key. The gate log says when it reused a
  cached result. Only a complete result (build passed, tests counted) is cached; delete
  the folder to force a fresh run. A result with failures from the environment is never cached, and an entry of an older
  version that holds failed tests is not used: see "A base run that failed from the environment" below.
- Project-only base builds (ADR 0296), off by default: set `gate.baseBuildsOnlyTestProjects` to `true` to save the solution
  build on the old code. Use it only when every test project references everything its tests need. It can miss: the old code can
  count fewer tests without any failure (test cases read from the output of a project that is not referenced, or a
  `<Compile Include="$(SolutionDir)...">` that matches nothing when a project is built alone), and then a removed test passes
  where the configured build would reject it with `tests.count`. With the setting on, when the plan is affected and names its test projects, the configured build covers
  them, `commands.test` is plain `dotnet test` and `commands.build` is `dotnet build` with at most one target, a solution file,
  and only options that mean the same for one project, `gate-base` builds only those test projects (with what they reference),
  one after the other. The result counts only when every build and test passed, the tests were counted and every project ran
  one. Otherwise the base is built and tested again as configured, and only that result is judged and cached. `gate-head` and
  `gate-basetests` always build as configured (`gate-basetests` in the kept base worktree or a new one, ADR 0329). Base results made with the setting on and off are cached apart. The gate reads
  the setting from the project's own config, never from the task's branch.
- An optional setup step (`commands.setup`, see below) runs on each clean checkout before build and test.
- A setup, build or test command may run for `gate.commandTimeoutMinutes` (default 30, between 1 and 1440, checked like
  `roles.<role>.timeoutMinutes`). A command that runs out of it is an infrastructure stop, not a task failure: see
  "A gate command that times out" below. The same limit applies to the build and test after a merge into the integration
  branch, to the slice commands and to the named-test rerun of a parked task.
- At most `gate.maxConcurrentTestSteps` gate test steps run at once (default 1, at least 1; ADR 0262), counted over every pool
  that uses the same workspace folder. A gate that has to wait writes `waiting for another gate's tests` to `gate-progress.txt`,
  `pool status` shows `waits for a test slot` with the minutes, and the wait does not count against the task's hours or a
  command's time limit. Its own test projects still run in parallel once it has the slot, and a cancelled, failed or timed-out
  gate releases it. A test project that takes over twice its median writes a slow-step line with the CPU and memory readings.
- A full test run that an agent starts (the configured test command, or a `dotnet test` without `--filter`) takes a slot of the
  same limit (ADR 0343). It waits before the command starts, so the wait uses up neither the command's timeout nor the agent's
  `timeoutMinutes` nor the task's hours, and its pool slot shows `waits for a test slot` too. A filtered run never waits. When no
  slot can be had (nobody answers, or after 6 hours), the run starts without one. `test-slot-log.txt` in the agent's run folder
  has one line for each full test run.
- One exception to that limit (ADR 0290): the run of only the new and changed tests on the old code (`gate-basetests`) with at
  most 5 test classes takes an extra slot of its own, so one more test step may run than the limit says, and it does not wait
  behind a full test step. At most one such run holds the extra slot in a workspace. A run there counts at once only when it
  proves something about the code: it passed, every failed test failed on an assertion (xUnit, NUnit or MSTest, recognised
  from the whole failure message), or a C# compile error stopped the build of the tests (the outcome is then "run not
  possible", as in the normal queue). Every other run is repeated at once in the extra slot
  ([ADR 0347](adr/0347-a-run-in-the-extra-slot-that-proves-nothing-is-repeated-there-at-once.md)). The repeat counts only when
  the same tests failed in the same way: each with the same message, apart from dates with a time, durations of a test reporter, temporary folders, local
  ports, GUIDs, process ids and memory addresses. Otherwise, also when the repeat passes, the run goes to the normal queue and only that result counts. A run goes
  there without the repeat at once when it can never be accepted: a timeout, a crash, a failure from the environment, a message that names
  a timeout, a wait that gave up, a cancelled task, a shortage of the computer (`EMFILE`, `ENOSPC`, no memory) or a killed program, a failed test without a message, no or unreadable result files, an `MSB`, `NETSDK` or `NU` error, or when a
  second run does not fit. Both runs share one `gate.commandTimeoutMinutes`, so the extra slot is held for at most that time. An
  assertion that waits (`Assert.True` on a wait, `Assert.InRange` on an elapsed time) still counts when only the load made it
  fail, more likely in the extra slot, because it often runs beside a full test run. A command line that the shell refuses is
  not repeated. `gate-progress.txt` says that a run is repeated at once, and why the repeat was or was not accepted.
  `gate-progress.txt` names the slot and the wait of every test step: `test slot: <normal|extra>, waited <n> s`. For a run that does
  not count it also names the rule and the first line of the refused message: `gate-basetests refused the run in the extra test slot: ...`.
- Test counts from report files: TRX that `dotnet test` writes into a folder the gate owns, JUnit XML, or Jest/Vitest JSON.
  Jest (`jest-junit`) and Vitest (`--reporter=junit`) can write the JUnit XML; its test names are read too, so a removed test is named.
  Summary text in the output is ignored, so a test that prints a fake summary changes
  nothing.
- The evidence chain: the work item, the stored triage result (and a hash of the work
  item text it was made for), the implementer's self-review, the reviewer's verdict.

## Full test suite only in the gate (`commands.fullTestsInGateOnly`)

For a project whose test suite takes longer than one shell command of an agent may run (10 minutes). One manual step,
by a person, because agents never change `.autopilot/`: in `.autopilot/autopilot.json` add
`"fullTestsInGateOnly": true` under `commands`, then restart the pool (on a build that has the setting).

```json
"commands": { "build": "dotnet build", "test": "dotnet test", "fullTestsInGateOnly": true }
```

The implementer and the reviewer are then denied the configured test command and a `dotnet test` without `--filter`;
`dotnet test --filter FullyQualifiedName~<TestClass>` is allowed. The gate still runs the tests, in the scope of
`gate.scope`. Off by default (ADR 0068, ADR 0093).

Also without the setting: a full test run of an agent waits for a test slot of the machine (`gate.maxConcurrentTestSteps`, see
above), and after three unfiltered test runs of about 10 minutes in one implementer run, further ones are
denied. A run stopped by `roles.<role>.timeoutMinutes` keeps its last tool calls and the worktree's diff stat in its
error; when it ended repeating the test suite it has the kind `TestLoop`, and the task's next implementer prompt asks
for filtered tests only.

## Setup command for clean checkouts (`commands.setup`)

A clean checkout has no installed dependencies and no virtual environment, so a build or a
test run can crash before it tests anything (for example pytest ending with exit code 3
because `conftest.py` imports a package that is not installed). `commands.setup` is an
optional command that prepares the checkout. It is absent by default and an existing config
without it behaves exactly as before.

```json
"commands": {
  "setup": "python -m venv .venv && .venv/bin/python -m pip install -e .[test]",
  "build": "...",
  "test": ".venv/bin/python -m pytest"
}
```

- **Where it runs:** on every clean checkout, before build and test, in the gate (base and
  branch), in the wizard check and in the pool post-merge check.
- **Failure:** a failing setup stops the run before build and test. The message names the
  setup command and shows its output ("Setup failed: the setup command ... did not succeed,
  so build and test were not run"); build and test are reported as skipped.
- **Cache:** a successful setup is remembered under `.autopilot/out/cache/setup/`, keyed by a
  hash of the setup command and of the lock files and manifests in the checkout
  (`package-lock.json`, `pnpm-lock.yaml`, `yarn.lock`, `poetry.lock`, `uv.lock`,
  `requirements.txt`, `pyproject.toml`, `go.sum`, `Cargo.lock` and similar). An unchanged key
  skips setup, but only while the checkout still holds the result: the cache records the
  install folders the setup left inside the checkout (`.venv`, `venv`, `node_modules`, at the
  root or one folder down) and skips only when they all exist. A new checkout (the gate's
  worktrees are deleted after use) therefore always runs setup again. A changed or missing lock
  file gives a new key, so setup runs again. A failed setup is never cached.
- **Windows:** the virtual environment's interpreter is `.venv\Scripts\python`, not
  `.venv/bin/python`. Detection proposes the one for the machine it runs on; use
  `python -m pip` through that interpreter rather than a `pip` path.
- **Detection:** the add-project analysis proposes it: Python with `requirements.txt` or
  `pyproject.toml` gets a venv plus `pip install`, and its proposed build and test commands
  run with the venv's interpreter (`.venv/bin/python -m pytest`), Node with a lock file gets `npm ci` (or the
  manager's frozen install), .NET gets none because restore is part of build.

## Generated reference files (`commands.regenerate`)

A project may generate files from its code, such as a settings reference that a test compares with the settings records.
Such a file is stale in a draft when the draft changed the code, and stale on the base when two changes merged one after
the other. `commands.regenerate` is a list of commands that rewrite them:

```json
{ "commands": { "regenerate": ["AUTOPILOT_UPDATE_DOCS=1 dotnet test tests/Autopilot.Cli.Tests --filter SettingsReferenceTests"] } }
```

- The pipeline runs the commands in the task's worktree after the implementer's last change and before the gate, again
  after the base branch was merged in, and again after a gate fix round. The default is no commands.
- Files the commands changed are committed on their own as `chore(docs): regenerate reference files`. A file that was
  already uncommitted before the commands ran is left out of that commit.
- Leading `NAME=value` words of a command become environment variables of the command, so the same line works on
  every platform.
- A command that fails (non-zero exit, or longer than 15 minutes) does not stop the run. The gate rejects with a
  `generated.regenerate` finding that names the command, so the failure reads as "this command failed", not as a
  failed test.

## What the wizard shows when a command fails

The check explains known exit codes in words (pytest 2 interrupted, 3 internal error, 4 usage
error, 5 no tests collected; `dotnet test` failures). When the output looks like an import or
module-not-found error it adds "dependencies are probably not installed, add a setup
command". The explanation and the first line show at once; the full command output is in an
expandable "Full output" block with a **Copy output** button, so it is never cut to one line.

## Rules

| Rule | Fails when | High risk |
|---|---|---|
| `scope.files` | more files outside tests changed than `gate.maxFilesChanged` (default 6); test files, documentation (`gate.docPaths`), generated files (`gate.generatedPaths`, default EF Core migration designers `**/Migrations/*.Designer.cs` and snapshots `**/Migrations/*ModelSnapshot.cs`; ADR 0228) and the task's own design mockup do not count (ADR 0136); generated files still count for `riskPaths` and are shown on their own line in the gate facts; the message lists the counted files | |
| `scope.source-lines` | added + removed lines outside tests, documentation (`gate.docPaths`) and the task's own design mockup above `gate.maxSourceLinesChanged` (150); test lines have no limit; the message lists each counted file with its lines (ADR 0136). `gate.preset` and a task's `gate:files=N` / `gate:source=N` labels change both size limits: see [POOL.md](POOL.md#gate-size-limits-presets-task-labels-precedence) | |
| `generated.regenerate` | a `commands.regenerate` command failed; the message names it | |
| `scope.binary` | a binary file changed | yes |
| `paths.allowed` | a changed path (or a rename's old path) is outside `writablePaths` | |
| `scope.task-paths` | the triage result has `taskPaths` (the task text limits the change) and a changed path (or a rename's old path) is outside them (ADR 0061); the task's own Spec mockup `docs/design/task-<id>-mockup.html` is always allowed (task 856), and so is an unchanged test file that the red-test step created and the base does not have (ADR 0317, see below) | |
| `paths.protected` | a change touches `.autopilot/`, the root `.mcp.json` or a `context` path | |
| `paths.risk` | a change touches `riskPaths` | yes |
| `paths.needs-person` | a change touches a built-in `MergeGate.NeedsPersonPaths` path: agent instructions and `.gitattributes` in any folder ([ADR 0341](adr/0341-auto-merge-needs-the-commit-the-gate-judged.md)), workflow files and prompts (ADR 0252), and the code that enforces the safety rules, such as the policy, the gate, its facts and the auto-merge rules ([ADR 0335](adr/0335-the-code-that-enforces-the-safety-rules-needs-a-person.md)). The pipeline, not the gate, holds it: when it is the only finding (build and tests pass, the reviewer approves) the change is published as a draft for a person, no retry is used and auto-merge refuses it; with other findings the fix round and the retry note name only those (ADR 0258) | yes |
| `security.answered-hold` | not a finding of the gate but a warning the pipeline adds to a passed decision (ADR 0307): the change is about security or authentication (label `security`; such a word in the title, the question of triage or its answer; a declared write path on `riskPaths`; a changed file that holds secrets; a changed file on `riskPaths` is refused by `paths.risk` and not held; a word in the text only when one of these sources is missing, triage rated the task high risk or rated it without knowing this rule, or a changed file is named after security, such as `SignIn.cs`, [ADR 0345](adr/0345-the-security-hold-judges-a-change-by-its-subject-and-not-by-its-text.md); the warning names what was found and where) and a person answered or commented on it, or whether one did could not be read (a labelled task reaches the gate only after a person answered, [ADR 0312](adr/0312-a-labelled-security-task-nobody-answered-gets-no-agent-work.md)). Held like `paths.needs-person`: published as a draft, no retry is used, no auto-merge; a note goes to `gate-log.txt` | |
| `tests.build` | the branch does not build | |
| `tests.pass` | the branch's tests fail; tests that also fail on the base do not count (see `tests.base-failing` below) | |
| `tests.count` | fewer tests than on the base (a warning instead, with a person's `consolidation` label: see below) | |
| `tests.cut-off` | the branch's test run ended without complete results, for the second time in a run (see below) | |
| `tests.skips` | tests newly skipped | |
| `tests.deleted` | a test file deleted or renamed out of the test paths | |
| `evidence.work-item` | no work item id | |
| `evidence.triage` | no triage, or triage did not say `agent-ready` | |
| `evidence.self-review` | the implementer gave no self-review | |
| `evidence.review` | no review, or the reviewer did not approve; for a delta attempt (ADR 0056), also an earlier review round that is missing or not an approval | |
| `existingtest.loosened` / `existingtest.removed` (what counts as an assertion, ADR 0303; held or rejected as in ADR 0203 and 0285) | besides `Assert.*`, `.Should()`, `expect(...)` and the like and the helpers of the same file, these count, so a changed or removed one is reported: Moq `.VerifyAll()`, `.VerifyNoOtherCalls()`, `.VerifySet(...)`, `.VerifyGet(...)` and `.Verify(...)` with a lambda or an open bracket at the end of the line; NSubstitute `.Received(...)`, `.DidNotReceive(...)` (also the `WithAnyArgs` forms and `Received.InOrder(...)`); in a C# file that uses Moq also `.Verify()`, `Mock.Verify(...)`, `.Protected().Verify(...)` and `.Verify(...)` with `Times.` on the line, so a `service.Verify(token)` of production code is not an assertion. A C# helper that asserts and that another file of the same test project declares (the nearest folder with a `.csproj`) is followed when it is called by its plain name, on `base` or on its class. Rows of table tests (`[InlineData]`, `[TestCase]`, `[DataRow]`, `test.each`) are held too, with limits (ADR 0313). Not followed: calls through an instance, a field or a namespace, helpers of another project or package (full list in ADR 0303). These additions never take away or soften what is reported without them (the one exception: in a raw string with several `$` signs, a hole that does not end before the string's closing quotes on that line is text). Only the added readings open a hole in such a string with as many braces as there are `$` signs, so that a single `{` in a `$$"""` string is text to them; the first reading takes a single `{` as before. One more reading (ADR 0316) reads a comment, a raw string and a verbatim string with a doubled quote in a C# hole closer to how C# does. Empty files and files that are not regular files (a pipe, a device) are left out of the search for helpers and a global using. An unchanged assertion is reported as `existingtest.loosened` too when a `return`, `throw`, `catch`, `if`, `#if`, a `finally` that returns or throws, or a framework call that ends the test was added before or around it that can keep it from running or failing (ADR 0340); a person approves it per assertion, a task line does not, and with such a finding the task line approves no other assertion change of that file either. In a red test the same is `redtest.loosened`, also when the implementer names the file in its doubts. New tests, helpers, code after the last assertion and a `return` of a lambda do not count | |
| `evidence.test-change` | code changed (a file that is neither a test nor documentation, `gate.docPaths`, default `docs/**`, `**/*.md`, `*.md`) but no test file gained a line (`gate.requireTestChange`); a docs-only change passes (ADR 0066), and so does a CSS-only change (every non-test file ends in `.css`); a rename counts by its old name too. For a .NET change with a base run (ADR 0191) a test class must also fail on the base or not build there; a class that passes on the base, or a comment-only test change, is rejected and the classes are named. The base run keeps the `--filter` of `commands.test` (`(<classes>)&(<filter>)`), so it sees only what the branch run sees; a class that this filter leaves out proves nothing and the gate warns and names it; when the classes that ran pass on the base and nothing else proves the change, it is held for a person (`evidence.tests-not-run` below). A filter that cannot be read for certain (single quotes, a backslash, a `$`, two filters) makes the base run not possible. A .NET change whose only test files with added lines are web code (`.ts`, `.tsx`, `.js`, `.jsx`, `.mjs`, `.cjs`, `.mts`, `.cts`) has no base run (ADR 0264), and so has one whose only such files are web code and Python (`evidence.tests-not-run` below); a data file, a snapshot or a `.csproj` among them is still rejected. Without a base run the added-line check stays and the gate warns. A task with the label `refactor`, set by a person (never by triage), needs no failing test; the gate names the label in a warning. `RedTestGuard.CheckExisting` (weakened, skipped or deleted assertions in existing tests) also runs in the default pipeline's gate. A changed assertion (`existingtest.loosened`) that is the gate's only finding is held for a person, not rejected: the task is parked (`AssertionChanges`) with each changed line listed, and the Inbox offers "Approve these assertion changes". It is parked whichever command ran it (`implement`, `implement --detach`, `run` or the pool), and `autopilot pool approve-assertions <id>` approves it too; `REJECTED.md` and the run message name both. After the approval the next run goes back to the gate on the held head, without the implementer. A line `Allowed assertion changes: <test file path>` in the task text approves a file up front (paths are repository-relative, comma or semicolon separated, not patterns). Approval covers the lines the person saw; further changes in a new head need a new approval (ADR 0203) | |
| `evidence.tests-not-run` | not a finding but a warning that holds a passed change for a person ([ADR 0336](adr/0336-python-tests-in-a-dotnet-project-hold-the-change-for-a-person.md)): the test command is `dotnet test`, every test file with added lines is web code or Python, and at least one is Python, so nothing ran them. Or the test classes that ran all pass on the base, nothing else proves the change, and the filter of `commands.test` leaves out another added or changed class. Or a class failed on the base only from the environment and nothing else proves the change ([ADR 0346](adr/0346-a-base-run-that-failed-from-the-environment-is-repeated-and-never-judged.md)). Held like `security.answered-hold`: published as a draft, no retry is used, no auto-merge | |

All rules run every time, so a rejection lists everything that is wrong at once.

### Red tests outside the task's paths

The red-test step may create a test file outside the task's paths. `scope.task-paths` leaves it out, and the warning
`scope.red-test` names it, only when all of this holds (ADR 0317):

- the step created the file: it was not there before the step, and it is not a rename, a link or a submodule;
- against the judged base the change at this path adds a file (also as the new path of a rename). When the base has a
  file there, for example one that another task merged meanwhile, the change is reported; so is a type change;
- neither the judged base nor the current tip of the base branch (the commit the pipeline takes as the base, and the
  remote-tracking branch when there is one) has anything at this path: no file, link, folder or submodule, also in another case, and no file in place of
  one of its folders. The tip counts even when the merge of the base before the gate was undone and the gate judges an
  older base. When the tip cannot be read, the file is reported;
- at the judged head its content and mode are those of the step's commit;
- it matches `gate.testPaths`, spelled exactly as git has it (another case or a backslash is another file);
- the pipeline's record `red-test-files.json` in the run folder says so. It holds the step's commit and each file's mode
  and blob id. With no record, or one that cannot be read, the file is reported. A clean start of an attempt removes it.

A test file that was there before the step is reported as before, also when the step only added a test to it: such a
task can still be rejected for a test that the pool wrote. The old path of a rename is never left out. No other rule reads
the record: `paths.allowed`, `paths.protected`, `paths.risk`, `paths.needs-person`, the size limits and the checks of
tests judge these files like any other. The gate of a conflict update reads the same record.

## Warnings

A warning never rejects a change. It is written to the `warnings` list in `gate.json`.

| Warning | Given when |
|---|---|
| `tests.count` | the test count is unknown, or it dropped on a task with the `consolidation` label (see below) |
| `tests.budget` | more lines were added to test files than `gate.maxTestLinesAdded` (default 400; 0 or less turns it off). Extend existing tests instead of adding new ones |
| `tests.base-failing` | tests that fail on the branch also fail on the base; it names them (ADR 0130) |
| `scope.red-test` | a file outside the task's paths is allowed because the red-test step created it, nobody changed it since and neither the judged base nor the current base branch has anything there; it names the files (ADR 0317) |

With `tests.base-failing`, `tests.pass` names only the tests that fail on the branch and not on the base, and there is
none when there is no such test. The gate's fix round gets only those names. The comparison uses the full test names,
theory arguments included, and the base cache stores them. When the names are not known to be complete (an older cache
entry, a Jest report, a counted failure without a name, an aborted run, a failed test command chained with `&&`), every
failure counts as `tests.pass`.

A `tests.pass` finding names the failing tests, up to 10 ("and N more" after), each with the first line of its failure
message, read from the same TRX, JUnit XML or Jest/Vitest JSON report. The names are in the gate report, `REJECTED.md`,
the failure the pool master reads, the notes of the next attempt and the fix round, and `gate-checks.txt` (a line
`Tests pass.detail=...` that the readers skip). When no name can be read, the finding keeps its short text and points to the gate log.

Test counts come from TRX (`dotnet test`), JUnit XML, or a Jest/Vitest JSON report, set by `gate.testReport`
(`kind`: `auto`, `trx`, `junit`, `jest-json`, `vitest-json`; `path`: a glob pattern relative to the checkout; default is auto-detect).
A test command that picks its projects from the diff (`nx affected`, turbo `...[ref]`, `--changedSince`, `--onlyChanged`) tests
different projects on the base and on the branch (ADR 0176). The gate reads the count per project from the reports (the `project`
attribute or property of a JUnit report, or the folder of the report file, such as `test-results/apps/gam/junit.xml`) and compares
only the projects both runs tested, so a test removed there is a count drop (ADR 0185). When the reports name no project, or the runs
share none, the count is not compared and the gate warns "Test count not compared".
When no supported report is found the count is unknown: the gate records the warning "test count unknown" (written to the `warnings` list in
`gate.json`, shown as "test count unknown" in the gate facts table, and printed by the CLI) and still applies the other rules (tests changed, build, tests passed).

The gate facts table also has the rows "Tests added" and "Tests removed": the full test names that ran on only one side,
with the count and the first 20 names (`gate.json` lists all, as `addedTests` and `removedTests`). When the names of
either side cannot be read, or the branch run was cut off, the rows say "unknown". A theory's cases count as one name.

## A labelled drop in the test count (ADR 0088)

A person may set the label `consolidation` on a task that merges duplicate tests (letter case is ignored). With it, a
lower test count is not a finding: `gate.json`, the gate log and `PULL_REQUEST.md` show a `tests.count` warning that
names every test that ran on the base and not on the branch, by full name, none cut off. Any drop is allowed.

- The names come from the same report files that are counted (TRX and JUnit XML), for the base (also from the cache)
  and for the branch. If they cannot be read (for example a Jest report), the drop stays the finding `tests.count`.
- The label affects only this rule. `tests.pass`, `tests.build`, `tests.skips`, `tests.cut-off` and `tests.deleted` are
  judged as without it.
- Only a person sets the label. The gate receives the task's labels through `Evidence.Labels`.

## The affected scope and docs-only changes

With `gate.scope: affected` the gate runs only the test projects that `GateScopeSelector` picks from the changed files
(a shared file, an unowned file or a project with no test falls back to the full suite, and the gate log says why).
Since ADR 0071:

- A change whose files are all under `docs/` or end in `.md` runs the build and no tests. The gate log says "tests
  skipped: only documentation changed, the build still runs". Base and head both count zero tests, so there is no
  `tests.count` or `tests.pass` finding. Docs files in a change that also has code files add no project and cause no fallback.
- With `gate.scope: full` (or unset) a docs-only change still runs the full suite.
- `gate.alwaysRunTests` (ADR 0253) lists test projects, each with an optional `dotnet test --filter`, that run in every
  affected plan (also the slice and conflict checks) whatever the change touches, for example the convention tests that
  check the whole source tree. A project the change already picked keeps its whole run; the filter only applies to a
  project that was not picked. A failing test fails the test step with its own message. Full and docs-only plans are
  unchanged. Empty by default.
- A test that fails on the branch in a test file the change does not touch is run again alone, up to 3 times (ADR 0161). It is flaky
  when any rerun passes, and the gate log lists every rerun with its result (`rerun 2 of 3: <test>: passed`). A test in a
  changed file is not rerun.
- A flaky pass still passes the gate, but it is shown (ADR 0189): the decision carries the warning `tests.flaky` with the test names,
  which is in the gate report, `PULL_REQUEST.md` and the pull request description, and the Inbox has one `flaky` item per task
  naming the tests (a person dismisses it). Each run with a flaky pass adds 1 to a per-test count kept in `flaky-tests.json` in the
  project's workspace folder. When a test reaches 3 such runs, one fix task is filed for it; while that task is open no second one
  is filed. A run in which every test passed the first time has no warning, no Inbox item and no count.
- The test step after each slice and after a resolved merge conflict uses the same selection, taken from the worktree's
  changes against the merge base: one `dotnet test "<project>" --filter "Category!=E2E" --no-build` per picked project, the flaky-test rerun
  (D-029) per project. A build-only selection runs the build command and skips the test command; the check passes when
  the build passes. A full or fallback selection runs the configured test command unchanged. The final merge into the
  integration branch is not changed.

The gate runs the picked test projects of one checkout at the same time, as `dotnet test` of the solution does (at most
one per processor): the slowest project, not the sum of all, sets the time of the step. Each project writes its TRX files into
a folder of its own and its output follows in the gate log in plan order; the counts and the failed test names are the same
as in a run one after another. When one project times out, the others are stopped and the gate stops as for any timeout.

An affected run leaves out the end-to-end test classes (`[Trait("Category", "E2E")]`, docs/TESTING.md): each per-project
command carries `--filter "Category!=E2E"`, joined with a `--filter` the configured command already has (ADR 0165). The
base and the branch run the same filter, so the counts compare. A test project with a changed source file that carries the E2E trait runs unfiltered, and the gate log line says so. A full run (`gate.scope: full`, a fallback to the full
suite, the post-merge check, the pool's final check and the daily run) has no such filter and runs every test.

## A red base and the skipped test projects

When the base commit's own test run has failed tests, the gate does not hide it (ADR 0162). `gate.json` has a `baseRed`
warning with the commit, the count and the names, the gate log says `the base is red: N tests`, and `REJECTED.md` and the
draft show it in the facts table. The change is not rejected for it, and the comparison with the base is unchanged. The pool
keeps one Inbox item per red base commit, not per task; a gate that finds a green base removes it.

With `gate.scope: affected` the log line also says which test projects were skipped and why: "skipped N: <projects>: no
project reference leads from them to <changed projects>". A change to a project that the Cli references (Web, Core,
ClaudeCode, Diagnostics, AzureDevOps) still reaches the Cli tests through the Cli's project reference.

## The ci scope: a narrow gate backed by CI (ADR 0236)

`gate.scope: ci` is opt-in for projects whose pull requests are checked by CI before merge. The gate builds the solution once,
picks the affected test projects as for `affected`, and runs in each only the test classes that cover a changed class (a class
named `<Class>Tests` or `<Class>Test`, or whose file names it) and the test classes the change added or changed. A change that
maps to no class (a file that is not C#, a changed test helper) leaves its test projects unfiltered; a docs-only change builds and
runs no tests. The full suite is left to CI on the pull request, which must be green before the pool merges (docs/POOL.md).

A changed `.js`, `.mjs`, `.css` or `.html` file under `wwwroot/`, and a changed `.js` or `.mjs` file of a test project, is mapped
too (ADR 0267): only the test projects that depend on its project are searched, and they run the classes that name the file, a
harness that loads it or a script that imports it. The test project of the site (`<Project>.Tests`) runs whole when none of its
classes names the file.

A filter that is too long for a command line is left off and the project runs whole; the log says so (ADR 0277).

- The gate log lists the filter (`== gate-ci: test filter: <project>: FullyQualifiedName~Ns.Class.|...`) and the source of the
  base result (`== gate-ci: base result from a fresh run of this gate | the cache for base tree <id> | the run of another task for
  the same base`). `gate.json` has the same as `testFilters` and `baseResultSource`; both are absent for the other scopes.
- A base result that already exists for the base tree and filter is used at once; the gate waits (`gate-wait`) only while another
  task is still computing the same one.
- `full` and `affected` are unchanged, and with them no CI status is read.

## A rejection the gate already knows

The reviewer's verdict is evidence the gate has before it builds anything. When it is missing or not Approve, the gate
rejects on the evidence and the diff alone and does not build or test (ADR 0052). `gate-log.txt`, `REJECTED.md` and
`gate.json` (`notBuiltOrTested`) say "not built or tested: the reviewer did not approve this head". The size, path, risk
and evidence rules still run. The implementer gets its fix round with the reviewer's findings as before; the build and
the tests run once the reviewer approves. A fix round that changes nothing, or whose implementer says in `notFixed`
that the finding is open while the reviewer still asks for changes, ends the run for a person: the pool parks the task.

## A test run that was cut off

When the branch's test command fails but the result files it left name no failed test, the run did not finish: it was
stopped, killed or its test process crashed. Its count is not compared with the base, so there is no `tests.count`
"drop" and no `tests.pass` (ADR 0052). The first time in a run the gate ends with the infrastructure error "The gate's
test run was cut off ...", handled like the timeout below, and the next run goes straight to the gate. A second time in
the same run it is the finding `tests.cut-off`. A test command that leaves no report at all fails as before.

## Waiting for another task's base result

Two gates with the same base share one build and test of it; the second waits. The gate log says how long ("-> waited
27 min for the other task"), the wait is stored as a step of its own (`gate-wait`), and it does not count against the
task's hours (`pool.budget.taskHours`).

## Run the build and test as another Windows account

Optional and off by default. With `sandbox.runAs` the gate starts `commands.build` and `commands.test` through a
process launcher that runs them as a separate Windows account, so code under test cannot read the person's profile:

```json
"sandbox": { "runAs": "agent" }
```

- Absent (the default): the commands run as the current user, exactly as before.
- The account's password is read from Windows Credential Manager (generic credential) under the target name
  `autopilot-sandbox/<account>`; store it once with `cmdkey /generic:autopilot-sandbox/agent /user:agent /pass:<password>`.
  The password is never put in the environment, written to disk, logged or shown in an error.
- The clean environment allow-list still applies (`ANTHROPIC_*` and `AUTOPILOT_*` are never passed). The variables that
  point into the person's own profile (`USERPROFILE`, `HOME`, `APPDATA`, `LOCALAPPDATA`, `TEMP`, `TMP`, `USERNAME`, ...)
  are left out and the account's profile is loaded instead.
- `autopilot doctor` reports an error when `sandbox.runAs` is set and no credential `autopilot-sandbox/<account>`
  exists (and on a platform without Credential Manager, where the setting cannot work).
- Windows only. Only the gate's build and test commands use it; the agents themselves still run as the current user.
  The account needs read and write on the gate's checkouts and the toolchain installed for it. This seam was not
  tried against a real second account yet; ADR 0109 stays `proposed`.

## A gate command that times out

When the setup, build or a test run on a clean checkout does not finish in `gate.commandTimeoutMinutes` (default 30), the
machine was too slow, not the change wrong (typical: several pool slots building and testing at once). The gate does not
judge the change:

- No finding is made: no `tests.pass`, no `tests.build`, and no `tests.count` "drop" from the partial result files of the
  stopped run. Those files are not read, and the run is never kept as a cached base result.
- The run ends with the infrastructure error "The gate timed out after N minutes ...". The pool handles it like a usage limit
  or a lost network: the task stays queued, no failure is counted, and the pool pauses for the `network` wait of `onFailure`.
- The next run goes straight to the gate on the same head, without the implementer and the reviewer. Only the first stop on a head is
  free in this way: after the second one the task starts a normal attempt, which uses a run of its budget.
- The gate log (`gate-log.txt` in the run folder) holds the output up to the timeout.

```json
"gate": { "commandTimeoutMinutes": 60 }
```

Raise the value when a full test run on a loaded machine needs more than 30 minutes. `autopilot doctor` keeps its own
fixed time for its build and test check.

## A base run that failed from the environment

A base run can fail because the computer ran out of something, not because of the code. The gate recognises only these signs ([ADR 0346](adr/0346-a-base-run-that-failed-from-the-environment-is-repeated-and-never-judged.md)):

- a test failed with the .NET exception about the inotify limit or "Too many open files" (also as an inner exception);
- the test platform says that the test host crashed. The same words in the message of a test do not count.

The number of failed tests is never a sign. What happens then:

- The base run is repeated once in the normal queue. The gate log and `gate-progress.txt` say `infrastructure failure: <cause>`.
- When the repeat fails from the environment too, the gate ends with the infrastructure error "The gate's base run failed twice because of
  the computer ...", handled like the timeout above: no finding, no failure counted, and the base is not reported as red.
- The result is never cached and never compared with.
- A new test that fails on the base only this way does not prove the change, also after its repeat or when the
  repeat gives no usable result. The report says "not proved", and the
  change is held for a person when no other class proves it.

A failure of this kind in the branch's own run is still a failed test.

## Rules enforced before the gate

The gate is the last line. Earlier, the PreToolUse hook stops the agent from:

- writing outside `writablePaths`, or to `.autopilot/`, `riskPaths` or `context` paths at all;
- reading or writing outside its worktree, inside `.git`, or through links;
- running shell commands other than the role's list, chaining or redirecting them,
  using variables, or passing options that write or read elsewhere (`--output`, `-o`,
  `--no-index`, absolute paths, `..`, and others). The implementer may always run the
  configured `commands.build` and `commands.test` lines exactly as written, plus extra
  trailing arguments that pass these rules;
- using tools without a policy (web access, subagents, other shells);
- going past its tool-call limit.

If the hook fails or times out, the call is denied.

## What the gate does not prove

It proves the change is small, in the right place, builds, keeps and passes the
tests, and went through triage and review. It does not prove the change is what the
person wanted. That is why a person approves every merge.
