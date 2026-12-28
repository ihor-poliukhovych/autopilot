# 0296. The base is built only for the test projects that run

## Status

accepted

## Date

2026-12-28

## Context

A gate builds the whole solution three times: the new code (`gate-head`), the old code (`gate-base`) and the new tests on the old
code (`gate-basetests`). The last two often need one or two test projects. Measured over 4.6 days, `gate-base` builds took 154
minutes and `gate-basetests` builds 258 (issue 995).

A project built alone is not the same as a project built with its solution. It may not build at all (`$(SolutionDir)`,
`Directory.Solution.props`, build dependencies or a platform mapping of the solution), and a test may read the output of a project
that it does not reference. The speed-up must not change what the gate accepts.

## Decision

- `gate-base` builds only the plan's test projects (with what they reference), one after the other, when all of this holds: the
  plan is affected and names test projects; the configured build covers each of them; `commands.test` is plain `dotnet test` with
  the default report; and `commands.build` is `dotnet build` with at most one target, which is a `.sln`, `.slnx` or `.slnf` file,
  and otherwise only options known to mean the same for one project. Any other argument keeps the configured build.
- That result is used only when it is wholly good: every build and every test run passed, the tests were counted, no test failed
  and every test project ran at least one test. Otherwise it is thrown away, neither judged nor cached, and the base is built and
  tested again the configured way in a new worktree.
- `gate-head` and `gate-basetests` run as before. Both outcomes of a new test that let a change through (it fails on the base, or
  does not build there) would have to be confirmed by the configured build, so building single projects first would save nothing
  in the ordinary case and add time to it. A filtered run of one project also misses a test file that another project compiles.

## Consequences

Good: in the ordinary case (the base is green) `gate-base` does not build the projects its tests do not use.

Bad:

- A base run that is not wholly good costs the project builds and their tests on top of the whole run of before. A base that stays
  red pays this once per base tree and plan, because the second result is cached.
- A break of the base in a project the plan's tests do not reference is not seen: no run of this gate builds that project on the
  old code, and the head build only shows the state of the new code. The configured build would have left the base counts unknown.
- A difference that makes nothing fail is not seen either, for example a property that only a solution build sets and that changes
  which tests are compiled, or a test that reports fewer cases when an output it does not reference is missing.
- The build time of `gate-basetests`, the larger of the two, stays.

## Alternatives considered

- Build single projects for `gate-basetests` too, and trust them only when all new tests pass: that is the case the gate rejects,
  so it saves nothing where changes are accepted.
- Trust a compile error of a project built alone without a second build: cheaper, but it rests on an argument about MSBuild, not on
  what the configured build does.
- One `dotnet build` with several project arguments: `dotnet build` accepts one project file.
- Parallel project builds: they share `obj` folders and fail at random.
