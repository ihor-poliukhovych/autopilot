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

The review of this change reproduced two cases with the real gate in which the base built project by project counts fewer
tests, stays green and is cached, so that a removed test passes where the configured build rejects it with `tests.count`:

- A theory takes its cases from the output of a project that the test project does not reference. Built alone, that output is
  missing and there are fewer cases, none of them failing.
- A test project takes sources in with `<Compile Include="$(SolutionDir)...">`. Built alone, the path matches nothing and the
  tests in those files are not compiled.

Neither shows in the result of the run, so no check of that result can catch them.

## Decision

- The speed-up is a setting of the project's gate, `gate.baseBuildsOnlyTestProjects`, **off by default**. Off, the gate builds,
  tests and caches as it did before. A person switches it on for a project whose test projects reference everything they need.
  The gate reads it from the project's own config, never from the branch it judges. Base results made with it on and off have
  different cache keys.
- With it on, `gate-base` builds only the plan's test projects (with what they reference), one after the other, when all of this holds: the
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

Good: with the setting on, in the ordinary case (the base is green) `gate-base` does not build the projects its tests do not use.
A project that leaves it off is judged as before.

Bad:

- Nothing is saved until a person switches the setting on.
- With it on, a base run that is not wholly good costs the project builds and their tests on top of the whole run of before. A base that stays
  red pays this once per base tree and plan, because the second result is cached.
- With it on, a break of the base in a project the plan's tests do not reference is not seen: no run of this gate builds that project on the
  old code, and the head build only shows the state of the new code. The configured build would have left the base counts unknown.
- With it on, a difference that makes nothing fail is not seen either: the two reproduced cases above, and anything like them,
  let a removed test through.
- The build time of `gate-basetests`, the larger of the two, stays.

## Alternatives considered

- On by default: the two reproduced cases would silently weaken the gate of a project that never asked for the speed-up.
- Detect such projects from their files (`$(SolutionDir)`, reads of other outputs): a test can reach another project's output in
  too many ways for a check of files to be complete.
- Build single projects for `gate-basetests` too, and trust them only when all new tests pass: that is the case the gate rejects,
  so it saves nothing where changes are accepted.
- Trust a compile error of a project built alone without a second build: cheaper, but it rests on an argument about MSBuild, not on
  what the configured build does.
- One `dotnet build` with several project arguments: `dotnet build` accepts one project file.
- Parallel project builds: they share `obj` folders and fail at random.
