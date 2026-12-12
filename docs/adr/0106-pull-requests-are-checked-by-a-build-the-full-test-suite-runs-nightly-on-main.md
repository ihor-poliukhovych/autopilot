# 0106. Pull requests are checked by a build; the full test suite runs nightly on main and a red night becomes an issue

## Status

superseded by 0159

## Date

2026-12-08

## Context

The full suite takes over ten minutes per operating system on the GitHub runners. Since D-028 the checks of a pull
request only built the solution, and the tests were meant to run locally before each pull request. That slowed every
pull request by 30 to 60 minutes of local runs and still let failing tests reach main unnoticed: an issue (893)
found five of them. Running the whole suite on every pull request in CI would be just as slow.

## Decision

- Pull request and push checks are build-only, on `windows-latest` and `ubuntu-latest` (the required checks), with a
  NuGet package cache. macOS runs only in the nightly run.
- The full suite runs every night on main on Windows, Ubuntu and macOS, and on demand (`workflow_dispatch`).
- A failing night (Windows or Ubuntu) opens one issue labelled `bug` and `tests-red` with the failing jobs, test
  names, run link and commit, or comments on the open one. A passing night comments "main is green again" on it.
  The run never closes the issue. The GitHub intake turns the issue into a task like any other bug.
- Before a pull request, people and agents run the build and the tests filtered to what they changed, not the whole
  suite. A red main is fixed by the `tests-red` task, not by every pull request that meets it.

## Consequences

- Main can be red for up to a day, and a pull request can break tests unnoticed until the night.
- Pull requests are checked fast and never wait for a macOS runner.
- Test failures collect in one place, one issue, instead of in each pull request.
- A test that fails only on Linux or macOS shows up the next morning.

## Alternatives considered

- Run the full suite on every pull request: slow, and flaky timing failures would block unrelated work.
- Keep tests only by hand (D-028): failing tests on main went unnoticed.
- Open one issue per failing test: noisy, and one cause often breaks many tests.
