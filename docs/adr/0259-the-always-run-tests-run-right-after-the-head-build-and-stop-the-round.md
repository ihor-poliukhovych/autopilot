# 0259. The always-run tests run right after the head build and stop the round when they fail

## Status

accepted

## Date

2026-12-22

## Context

Cheap convention tests (file size, ADR structure, prompt budget, test conventions) failed only after the gate's 10 to 15 minute
full test run, so each slip cost a gate round plus a fix round (tasks 1171, 1174, 1175). ADR 0253 added `gate.alwaysRunTests`, a
list of test projects with an optional filter that the affected scope always adds to its plan; dev-autopilot sets it to the
Core.Tests conventions filter. Those entries still ran together with everything else.

## Decision

- No new setting. `gate.alwaysRunTests` is reused. When it is set and the test command is plain `dotnet test` with the default
  report setting, the head run (`GateFactsCollector.BuildAndTestCommitAsync`, label `gate-head`) runs the entries right after the
  build and before the full test step, in the log under `gate-head always-run`.
- When any entry fails, the round stops there with that failure: the result is a failed test run with their failed tests, and the
  full head test step is never started (no `gate-head test started` line). The fix round follows within about a minute.
- The round stops only when at least one failed test is not also failing on the base (ADR 0130 turns shared failures into a
  warning, so stopping on them alone would pass a branch whose full run never happened). When every failure is on the base, or the
  base's failed names are unknown, the full run follows as before and judges the branch.
- When they pass, nothing is kept from that run. The full run (or the affected plan, which still adds the entries by ADR 0253)
  follows unchanged, so its verdict is unchanged and the always-run tests are counted once in the head test count.
- With an empty list, or a test command that is not plain `dotnet test`, the gate runs exactly as before. The base run has no
  early stage.
- Every test class in the Core.Tests `Conventions`, `Docs` and `PromptBudgets` namespaces carries
  `[Trait("Category", "Convention")]`, and a test fails when one lacks it, so a new convention test cannot miss a filter on that trait.
- The implementer prompt names the entries as `dotnet test` commands in its commands section when the list is set, and names
  nothing when it is empty, so the agent runs them before the gate.
- `AutopilotPipeline.Steps.cs` is split: the red-test and implementer steps moved to `AutopilotPipeline.TestFirstSteps.cs`.

## Consequences

- This adds an earlier stop; no check is loosened and no verdict changes.
- A passing early stage costs the entries' run time twice (once early, once in the full run). They are meant to be cheap.
- A project that wants the early stop sets `gate.alwaysRunTests` (dev-autopilot: the Core.Tests project with the Convention trait).

## Alternatives considered

- A new `gate.conventionsFilter` setting: rejected by the owner; ADR 0253's list already names these tests.
- Counting the early run in the head count and leaving those tests out of the full run: more complex and changes the count the
  gate compares with the base.
- Only the implementer-side hint: does not stop an agent that skips it.
