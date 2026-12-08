# 0071. Slice and conflict checks follow the gate's affected selection, and docs-only changes run the build with no tests

## Status

accepted

## Date

2026-12-07

## Context

`gate.scope: affected` (`GateScopeSelector`) lets the gate run only the test projects that the changed files reach.
The checks the pipeline runs earlier did not use it: the test command after each slice and after a resolved conflict
ran the whole suite, so a task paid for the full suite many times before the gate even started. A change that only
touches `docs/**` or Markdown files also fell back to the full suite in the gate ("belongs to no project"), although it
cannot change a test result. Task 657 asked for one selection everywhere and no full suite for docs.

## Decision

- **Docs-only is a build-only plan.** With scope `affected`, when every changed path (and every old path of a rename) is
  under `docs/` or ends in `.md`, `GateScopeSelector.Select` returns `TestPlan.DocsOnly`: it builds, runs no test
  project, and its log line says "tests skipped: only documentation changed, the build still runs". The gate builds
  base and head, runs no tests and counts zero tests on both sides, so it reports no `tests.count` or `tests.pass`
  finding. A docs file next to a code file is ignored by the selection: it adds no project and causes no fallback. With
  scope `full` (or unset) nothing changes: a docs-only change runs the full suite.
- **Slice checks use the same selection.** With scope `affected`, the test step after a slice (and after a slice-review
  fix) takes the changes of the worktree against the merge base of the base commit (committed, uncommitted and
  untracked files), asks `GateFactsCollector.PlanForCheck` and runs one `dotnet test "<project>" ... --no-build` per
  picked project. A full or fallback plan (no merge base, a test command that is not plain `dotnet test`, `gate.testReport`
  set, a shared file) runs the configured test command unchanged. A build-only plan runs the build command and skips the
  test command; the check passes when the build passes.
- **The check after a resolved conflict uses it too** (`CheckAfterMergeAsync`), with the same rules.
- **The flaky-test rerun (D-029) still applies** to every affected test run, per project.
- Setting `gate.scope` to `affected` in `.autopilot/autopilot.json` stays a person's change (ADR 0005).

## Consequences

Good: slices and conflict checks cost what the gate costs for the same change; a docs-only task builds and does not
run tests; one selector decides everywhere.

Bad: an affected selection can miss a test that depends on a docs file (for example a test that reads `docs/` or a
Markdown file as data). The gate has the same blind spot already for non-project files, and `full` remains the setting
for such a project. The slice check reads git state once more per slice. The final merge into the integration branch
still runs the full commands (unchanged).

## Alternatives considered

- Skip tests for docs only in the gate: the slice and conflict checks would still run the full suite.
- Treat docs as "no project" and keep the full fallback: it is the behaviour the task asked to remove.
- Select projects from the committed diff only: an uncommitted slice would then be checked with a wrong or empty set.

## Note (merge of the integration branch into main)

The check after a resolved conflict runs the build only (ADR 0069), so the clause "The check after a resolved conflict uses it too" no longer applies: no test command runs there.
