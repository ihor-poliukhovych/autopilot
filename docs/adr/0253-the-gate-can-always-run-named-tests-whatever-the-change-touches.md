# 0253. The gate can always run named tests, whatever the change touches

## Status

accepted

## Date

2026-12-21

## Context

With `gate.scope` "affected" or "ci" the gate runs only the test projects the change reaches. Two changes that touched
only `src/Autopilot.Cli` and `src/Autopilot.Core/Pipeline` passed the gate, but CI failed on
`Autopilot.Core.Tests.Conventions.SourceFileSizeTests` (a file over 1500 lines). The convention tests check the whole
source tree, but the gate never ran `Autopilot.Core.Tests` for a Cli-only change.

## Decision

A new setting `gate.alwaysRunTests` is a list of entries, each with a test `project` path and an optional
`dotnet test --filter` expression (`filter`). It is empty by default, and then plans are unchanged.

`GateFactsCollector.PlanFor` merges the entries into every affected (not full, not build-only) plan, so the gate and the
slice and conflict checks (`PlanForCheck`) both get them. A project that is not in the plan is added and runs with the
entry's filter. A project the change already picked keeps its whole run: the entry's filter never narrows it. The plan's
description names the always-run tests. A failing test fails the gate's test step with its own message.

The setting is generic (project and filter) and not a fixed convention filter in code, because the gate code is a path
that needs a person, and other projects have their own whole-tree tests (lint, architecture, license checks). After the
merge a person sets, in `.autopilot/autopilot.json`, the project `Autopilot.Core.Tests` with the filter
`FullyQualifiedName~Autopilot.Core.Tests.Conventions`.

## Consequences

Good: a rule that checks the whole tree fails in the gate, in seconds, not only in CI.

Bad: each entry adds a test project build and run to every affected gate; a wide filter costs time. An entry for a
project that does not exist in a checkout is skipped with a log line, as any planned project.

## Alternatives considered

- A fixed extra filter on `Autopilot.Core.Tests` in the gate code: works for this repository only.
- Running the full suite in the gate: it is what `gate.scope` "affected" avoids.
