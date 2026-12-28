# 0294. The old code is built only for the test projects that run

## Status

accepted

## Date

2026-12-28

## Context

A gate builds the whole solution three times: the new code (`gate-head`), the old code (`gate-base`) and the new tests on the old
code (`gate-basetests`). The last two often need one or two test projects. Measured over 4.6 days, `gate-base` builds took 154
minutes and `gate-basetests` builds 258 (issue 995).

## Decision

- When `commands.build` is a plain `dotnet build` of a solution (no `&&`, `;`, pipe or project file as the target),
  `commands.test` is plain `dotnet test` with the default report, and the plan is affected and names its test projects,
  `gate-base` builds only those test projects and `gate-basetests` only the projects its new test files belong to. A build
  of a project builds what it references.
- The projects are built one at a time, each by `BuildCoverage.BuildCommandFor`, never by several `dotnet build` at once in one
  worktree: they would write the same `obj` folders. The tests then run per project with `--no-build`.
- `gate-head`, every full-suite plan and every other build command run the configured build unchanged. A project of the plan
  that does not exist on the old code is left out; with none left the configured build runs.
- The cache key of a base result already holds the plan's test projects (`TestKeyFor`), so a result built for one project does
  not serve a plan with two.
- A new test file that does not compile on the old code fails only its own project: those classes are `DoesNotBuildOnBase`, and
  the new classes of the other projects are run and judged one by one. A new test file with no single project on the old code
  runs the configured build as before.

## Consequences

- Less build time on the old code, in proportion to how much of the solution the plan leaves out.
- A project-only build skips projects the tests do not reference, so a break there shows only on the head build, which is the one
  that judges the branch.

## Alternatives considered

- One `dotnet build` with several project arguments: `dotnet build` accepts one project file.
- Parallel project builds: they share `obj` folders and fail at random.
