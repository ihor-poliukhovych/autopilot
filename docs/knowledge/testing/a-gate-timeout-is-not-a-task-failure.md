---
title: A gate timeout is not a task failure
kind: rule
tags: [gate, timeout, infrastructure, tests, pool]
status: current
updated: 2026-12-03
sources: [694, 679, 685]
roles: [triage, implementer, reviewer]
---
# A gate timeout is not a task failure

The gate builds and tests the base and the branch on clean checkouts. Each setup, build or test command may run for
`gate.commandTimeoutMinutes` (default 30). When one runs out of it, `GateFactsCollector` throws `GateTimedOutException`
(text "The gate timed out after N minutes ...") instead of returning facts.

- There is no `tests.pass`, `tests.build` or `tests.count` finding: a stopped run has partial TRX files, and reading them gave
  the false "test count dropped from 5059 to 1778" on 3 Dec 2026. They are not read.
- `InfrastructureErrors.Classify` recognises the text, so the pool keeps the task queued, uses no retry and pauses (network
  wait of `onFailure`). Do not add a new rejection path for it.
- A timed out run is never stored in the base cache.
- The check after a merge into the integration branch uses the same limit and the same text, so the park is
  `MergeUndoneInfrastructure`, not `MergeUndone`. Before 5 Dec 2026 it had a fixed 30 minutes and parked task 703 for a
  person although every test had passed (the last test project was still running).
- When many slots run at once and the suite is slow, raise `gate.commandTimeoutMinutes`; do not lower the number of tests.

- A test command that ends early without a timeout (killed, crashed) is handled the same way the first time; see
  `pipeline/known-gate-rejection.md` (ADR 0052).

Decision: ADR 0034 (D-080). Reference: `docs/GATE.md`.
