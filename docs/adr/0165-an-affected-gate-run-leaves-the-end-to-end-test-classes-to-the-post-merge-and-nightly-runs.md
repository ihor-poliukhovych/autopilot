# 0165. An affected gate run leaves the end-to-end test classes to the post-merge and nightly runs

## Status

accepted (the base cache key rule is replaced by [0281](0281-the-base-cache-is-keyed-on-the-tree-and-serves-a-plan-from-the-runs-that-cover-it.md))

## Date

2026-12-13

## Context

Task 1033. Under `gate.scope: affected` (ADR 0071, 0108, 0162) the gate runs the test projects that a changed project
reaches by project reference. `Autopilot.Cli` references Web, Core, ClaudeCode, Diagnostics and AzureDevOps, so almost every
change reaches `Autopilot.Cli.Tests`, and that assembly is most of a full gate run (about 43 minutes). The reach rule
cannot save it.

Most of that time is in the end-to-end classes: 23 test classes carry `[Trait("Category", "E2E")]` (docs/TESTING.md). They
run whole pipelines, pool runs and eval runs against real git repositories. ADR 0164 already uses the trait: a pull request
runs `dotnet test --filter "Category!=E2E"` and the end-to-end classes run every night on main. The measured times are in
the pull request of this record.

Two designs were possible: a second test project for the slow classes, or the category that already exists.

## Decision

- The command that the gate builds for one picked test project (`GateFactsCollector.AffectedTestCommand`) carries
  `--filter "Category!=E2E"`. When the configured test command has a `--filter` already, the two are joined as
  `(<configured>)&Category!=E2E`; a filter that already leaves out `Category=E2E` stays as it is. The same command is used for
  the base checkout and the branch, so the counts and names compare like with like (`tests.count`, `tests.base-failing`).
  The test step after a slice or a resolved merge conflict uses the same command.
- A test project that has a changed test source carrying the trait (`[Trait("Category", "E2E")]` in the file, read from the
  checkout) runs without the filter, so an edit of an end-to-end class is tested by the gate. The gate log line says
  "end-to-end classes run too in <project>: a changed file there carries the E2E trait". Other picked projects keep the filter.
- A full run has no filter and runs every test: `gate.scope: full`, a fallback to the full suite (a shared file, a file in no
  project), the post-merge check, the pool's final check and the nightly run of ADR 0164. The end-to-end classes are therefore
  tested after the merge and every night, as ADR 0164 says for pull requests.
- There is no new setting and no new rule in `GateScopeSelector`: the reach rule is unchanged, and the category is the one
  mechanism for "slow" (ADR 0164, docs/TESTING.md). Other languages' test commands are not touched; only the command built
  for `dotnet test` gets the filter, and a project with no test class of that category is not affected by it.

## Consequences

Good: a change in `src/Autopilot.Web` (or any project the Cli references) runs the fast Cli tests in the gate and not the
end-to-end classes; the gate takes the fast part of the Cli time, not all of it. The nightly and post-merge runs still run every
Cli test.

Bad: a change that breaks only an end-to-end class, through a source file, is found after the merge or at night, not in the
gate. A person who wants them in the gate runs `gate.scope: full` or the full `dotnet test` before a push (docs/TESTING.md).
A change that edits an end-to-end test class runs the whole project, so it costs the full time of that project; only the
trait in the changed file is looked at, not a base class or a helper the class uses.

## Alternatives considered

- A separate test project (for example `Autopilot.Cli.E2E.Tests`): the reach rule would pick it for the same changes as
  `Autopilot.Cli.Tests`, because it references the Cli too, so it would save nothing unless the selector learned a second rule
  ("never by reach"). It also needs the shared helpers (`TestSupport`, `TestRepo`, databases) in both projects, and moves 23
  classes. The category is already on the classes and already used by ADR 0164.
- A `gate.testFilter` setting: a second place for the same choice; ADR 0162 declined a second setting for the reach rule too.
