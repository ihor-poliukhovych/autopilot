# 0281. The base cache is keyed on the tree and serves a plan from the runs that cover it

## Status

accepted

## Date

2026-12-26

## Context

Task 1249. The gate caches the base result under a key made of the base tree, the build command, the test command (with the
end-to-end marker and the picked projects of an affected plan, ADR 0165) and the tool version. A base tree that another gate had
tested in full was therefore built and tested again whenever the plan's test command differed: task 1224 ran `dotnet test
"Autopilot.slnx"` on tree 50adc4e38515 (29 min), task 1225 ran the same tree as six per-project commands (31 min), and 10 of 11
gates in 24 hours ran the base fresh, each for 14 to 41 minutes. Two scoped plans on one tree did not share either, and the
result of a branch that `StoreHeadAsync` stored could not serve a later plan with other projects.

## Decision

- The cache file key is `SHA-256(gate-base/v5, tree, build command, tool version)`. The test command and the plan are no part of
  it. The version tag is raised from v4 to v5, so an entry written under the old rule is never read. This replaces the key rule
  of ADR 0165 (the test command, the picked projects and the end-to-end marker in the key); the rest of ADR 0165 stands.
- One entry per tree holds every test run of it: for each run its test project (`*` for the whole configured command), its
  `--filter` and whether end-to-end classes ran, and for each test its name, project, category and result counts, next to the
  `TestNames` and `FailedNames` the entry already had.
- A plan is split into parts: the whole command is one part; an affected plan has one part per test project with its filter and its
  end-to-end setting. A stored run covers a part when it ran that project (or the whole command), without a filter or with the same
  filter, and with end-to-end classes unless the part leaves them out. A run that left the end-to-end classes out never covers a plan
  that needs them. A whole-command plan with no whole-command run stored is checked project by project when the entry knows the test
  projects of the tree.
- When every part is covered the plan's result (counts, names, failed names, verdict) is computed from the stored tests, with the
  filter evaluated on name and category (`FullyQualifiedName`, `Name`, `Category` with `=`, `!=`, `~`, `!~`, `&`, `|`). A filter
  that cannot be read covers nothing. When only some parts are covered, only the rest runs; its run is merged into the entry and the
  result is that of the whole plan. An entry whose runs have no test list (a report without test names) serves only the same runs.
- The log says which parts came from the cache: `== gate-base (<sha>): 6 of 6 projects from the cache (made ...)`, or `1 of 2 projects
  from the cache ...; running the other 1: <project>`.
- Unchanged: a test command that picks its projects from the diff is never cached (ADR 0176, 0185); a build-only plan is stored and
  served as its own part; the same-base wait (D-035) shares one run and reads the entry for its own plan afterwards; the head reuse
  needs the same head commit and a passing result; a run that stopped early, timed out or counted no tests is not stored.

## Consequences

Good: a base tree tested once in full (or in any covering set of projects) is not built and tested again by a gate with another plan;
a merged branch's stored full result serves the next task's base. The counts compare like with like because both sides use the same
parts.

Bad: the test command's own flags other than `--filter` are no longer in the key, so a change of them alone does not miss the cache
(the build command and the tool version still do). The category of a test is read from the report; a report that carries no category
for an end-to-end test makes a run with end-to-end classes unable to serve a plan without them, which runs again. The entry grows with
the test list (one name per test).

## Alternatives considered

- Keep the test command in the key and add a second index by tree: two places to keep in step, and no merge of results.
- Compare only counts per project: cannot serve a name filter, and the added-or-removed-tests rule needs names.
