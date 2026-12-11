---
title: How the gate counts tests that are not dotnet test
kind: feature
tags: [gate, tests, junit, python, javascript]
sources: [9]
updated: 2026-12-03
---
# How the gate counts tests that are not `dotnet test`

Task 9 made the gate count tests from report files for Python and JavaScript projects. Code:
`TestReportCounts` (`src/Autopilot.Core/Facts`), `UsesHarnessTrx` and `ReadRunCounts` in `GateFactsCollector`.

## Two ways to count

- **Harness TRX.** Only when `commands.test` starts with `dotnet test` and `gate.testReport` is left at its default
  (kind `auto` or `trx`, no `path`). The gate adds its own TRX logger and reads a fresh folder outside the checkout.
- **Report in the checkout.** Every other case. The gate reads the files the test command wrote into the checkout:
  TRX, JUnit XML (`testsuites`/`testsuite` root) or Jest/Vitest JSON (`numTotalTests`). With no `path` it looks at
  `TestReportCounts.DefaultPatterns` (`junit*.xml`, `test-results/**`, `reports/**`, `jest-results.json`, `**/jest-results.json`, ...,
  `**/TestResults/**/*.trx`); `node_modules` and `.git` are skipped. The test command itself must write the report
  (`pytest --junitxml=junit.xml`, a Jest or Vitest JUnit reporter); the gate adds nothing to it.

## Rules a reader would miss

- `gate.testReport.path` is a glob and every match is read and summed. In an Nx workspace Jest runs from each
  project folder, so `nx affected -t test -- --json --outputFile=jest-results.json` leaves one report per project;
  the defaults include `**/jest-results.json` and `**/vitest-results.json`, or set `path` yourself.
- Only files this run wrote count: the gate takes a snapshot of the matches before the test command, and a report
  that is unchanged after it (a stale one from an older run, or a committed one) is ignored. Projects Nx did not
  test therefore add nothing.
- A report already in the checkout before the run (committed) is ignored unless the run rewrites it (size and write
  time snapshot taken before the test command).
- With kind `auto` and no `path`, a file that is not a report is skipped quietly; with a `path` or an explicit kind,
  a file that does not parse is an error and the count is unknown.
- No report found means the test count is unknown: a warning in the gate result, the other rules still apply.

## What a non-`dotnet test` command loses

The following work only with the harness TRX, so a command such as `cd backend && dotnet test && cd ../frontend && npm test`
(it does not start with `dotnet test`) or any `gate.testReport.path` turns them off:

- affected tests (the gate runs the full suite: "the test command is not dotnet test" / "gate.testReport is set");
- the one more run of up to 10 failed tests (D-029, D-061), so flaky tests fail the gate;
- the re-run of named tests in `ParkEvidenceCollector` ("the test command is not a dotnet test command").

A chained command that contains `dotnet test` gets no TRX logger; add `--logger trx` to it, or the .NET part is not
counted.

## Trap

`GitClient.RunOutputPatterns` keeps `TestResults/`, `*.trx`, `coverage*` and `*.log` out of commits, but not
`junit.xml`, `test-results/` or Jest JSON. A report written inside the worktree by an agent's test run can end up
in the commit; point the reporter at those names only if they are git-ignored in the project.
