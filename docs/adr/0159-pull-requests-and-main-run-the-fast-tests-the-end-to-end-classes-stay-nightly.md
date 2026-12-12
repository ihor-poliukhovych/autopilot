# 0159. Pull requests and main run the fast tests; the end-to-end classes stay nightly

## Status

accepted

## Date

2026-12-12

## Context

ADR 0106 made the checks of a pull request build-only and moved the tests to a nightly run of main. Main was then red
for four nights in a row (9 to 12 December): the tests that failed were not caught by any pull request, and the nightly
`report` job could not open its issue because its jq filter did not compile (`\(` starts a string interpolation in jq).
The end-to-end classes (`Category=E2E`) are about three quarters of the CLI test time; the rest of the suite is quick.

## Decision

- Pull requests and pushes to main build and then run `dotnet test --filter "Category!=E2E"` on `windows-latest` and
  `ubuntu-latest`, in the same jobs as before, so the required check names do not change.
- The full suite, the end-to-end classes included, still runs every night on main and on demand on Windows, Ubuntu
  and macOS. A manual run tests the branch it is started on.
- A red night on Windows or Ubuntu still opens or updates the `tests-red` issue. The jq filters of the report job are
  files in `.github/ci/`; `.github/ci/lint-report-filters.sh` runs them on a sample in every pull request and in the
  report job, so a filter that does not compile fails visibly.

## Consequences

Good: most test failures show in the pull request that causes them; a broken report filter cannot hide a red night.

Bad: pull request checks take longer (the fast tests, a few minutes more); a test of an end-to-end class that fails
is still found only at night, and a test that fails only on macOS is found only at night.

## Alternatives considered

- Keep the pull request checks build-only (ADR 0106): red nights went unnoticed.
- Run the full suite on every pull request: 30 minutes or more per run, and slow timing failures would block
  unrelated work.
