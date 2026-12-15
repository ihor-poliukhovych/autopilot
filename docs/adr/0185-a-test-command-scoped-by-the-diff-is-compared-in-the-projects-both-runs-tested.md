# 0185. A test command scoped by the diff is compared in the projects both runs tested

## Status

accepted

## Date

2026-12-15

## Context

ADR 0176 stopped the gate from comparing test counts for a command that picks its projects from the diff (`nx affected`, turbo
`...[ref]`, `--changedSince`, `--onlyChanged`), because the base and the branch tested different project sets. That removed a false
rejection and also a true one: a test deleted in a project the branch tested was no longer caught (issue #627).

The test reports often name the project: one Jest report per project under Nx, in the folder of that project, or a JUnit report with a
`project` attribute or property. Then the two runs can be compared where they overlap.

## Decision

- This record supersedes ADR 0176 and keeps what it decided, except the count comparison: the gate recognises a diff-dependent test
  command; no result of such a command is read from or written to the base cache, and no head result is reused or kept as a base; the
  base is still built and tested, so a red base is still reported.
- The test report reader (`TestReportCounts`) returns the test count per project (`TrxCounts.ProjectTotals`). A project is the `project`
  attribute of the root element of a JUnit report, or its `project` property; otherwise the folder of the report file relative to the
  checkout, without generic report folders in front (`test-results/apps/gam/junit.xml` is `apps/gam`). A report in the checkout root or
  only in a generic folder names no project, and then the projects of the whole run are unknown.
- For a diff-dependent command the gate compares `tests.count` over the projects present in both the base run and the branch run. Both
  counts of the facts are the sums over these projects, and a drop is a finding that names them. A project only one run tested is not
  counted.
- When either run names no project, or the two runs share none, the gate warns as before ("Test count not compared") and the added and
  removed test names stay unknown.
- The names of the added and removed tests, and the skipped count, are not narrowed to the shared projects by this record.

## Consequences

Good: a test removed in a project the branch tested is caught for `nx affected` and the like; a one-app change after a shared-library
change is still not rejected, because the library is not in the branch's run.

Bad: a project the branch did not test is not checked at all; a report that names no project (one report for the whole run) still gets
only the warning. A folder-derived project name depends on where the test command writes its reports.

## Alternatives considered

- Run the base with the branch's project list (`nx run-many --projects <list>`): needs a command rewrite per tool and a second base run.
- A setting that marks a custom command as diff-dependent: detection is still by command text; not needed for this change.
