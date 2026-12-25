---
title: Test repositories are copied from templates
kind: feature
tags: [testing, git, performance, windows]
status: current
updated: 2026-12-06
sources: [D-098, D-103]
roles: [implementer, reviewer]
---
# Test repositories are copied from templates

The CLI test project was the slowest one: 25 to 31 minutes for about 750 tests on a loaded Windows computer. Nearly
all of that time was spent starting `git` processes. The decision is D-098; the rule is in `docs/TESTING.md`, "Real
processes".

## What was measured (5 and 6 Dec 2026, one computer with the pool running)

- One full run started about 11,100 `git` processes and 140 `cmd.exe`. Their summed run time was larger than the summed
  test time.
- Starting any process was slow: `cmd /c exit` took about 260 ms, `git rev-parse HEAD` about 400 ms, and a `git` call
  inside the test host 0.6 s on average while four tests ran at once.
- `TestRepo.CreateAsync` made 9 `git` calls (init, three config, add, reset, status, commit, rev-parse), about 440
  times per run: about 4,000 calls only to set up repositories.
- A pipeline test makes about 50 `git` calls; 9 are its repository, the rest the pipeline's own work.

## What changed

`TestRepo.CreateAsync` builds one template repository per set of files in a test host (`RepoTemplates` in
`tests/Autopilot.Cli.Tests/TestSupport.cs`) and copies the folder for every test. The template folder is deleted when
the test host ends. Same files give the same commit hash in every copy; each test still has its own folder.

Paired runs, both versions at the same time on the same computer:

| Tests | Before | After |
|---|---|---|
| Task, project and repo-assets command tests (71) | 163 s | 71 s |
| Pool unattended tests (32) | 450 s | 359 s |
| Whole project (776) | 25 m 51 s | 22 m 56 s |

One after the other on a quieter computer, the whole project took 11 m 46 s before and 8 m 31 s after; the load changed
between the two runs, so this pair is rough.

The whole project gains least: pipeline, eval and pool tests spend most of their `git` calls in the product, and the
computer was saturated by the pool during the runs.

## End-to-end classes left out of a local run (D-103)

The 19 classes that run the whole pipeline, a pool run or an eval run have `[Trait("Category", "E2E")]`. A local run
while working may use `dotnet test --filter "Category!=E2E"`; the run before a push takes every test
(`docs/TESTING.md`, "End-to-end tests"), because pull request checks on GitHub run only the fast tests and the full suite runs once a day
(ADR 0164, 0266).

Measured at the same time on the same computer: `main` with every test took 16 m 19 s (778 tests); this branch
without the end-to-end classes took 6 m 11 s (583 tests).

## Rejected

- **More test threads.** Eight threads instead of four were not faster on a saturated computer (286 s against 175 to
  222 s on a 60-test subset), and four were set on purpose in #139 so pool tests do not starve.
- **Calling `mingw64\bin\git.exe` instead of the `cmd\git.exe` launcher: now done (ADR 0265, D-126).** It was first
  rejected as "no clear gain in a test run". Issue #907 measured it under full gate load: about 400 `git.exe` processes
  in 30 seconds, most with the wrapper as parent, and `git --version` at 384 and 334 ms through the wrapper against
  150 and 129 ms directly. `GitExecutable` now starts the real file with the environment the wrapper set up.
- **A fake git for pipeline tests.** A large rewrite that loses the real worktrees those tests exist to check.
- **Merging tests to run fewer pipelines.** It lowers the test count.

## Not shown

- How much of the process start time is antivirus scanning and how much is load: the computer was never idle.
- Whole-project numbers vary by minutes between runs with the same code, depending on what else runs.
