# 0034. Review severity: only important findings block

## Status

proposed

## Date

2026-12-03

## Context

Task 687 asked for a severity field (important, nit, pre_existing) in the reviewer, attack and judge schemas, validated
by `OutputParser`, so that only important findings send a run to a fix round. The reviewer already splits its answer
into findings and notes, and `GateFix`, the `REJECTED.md` findings text and `ParkEvidenceCollector` read that split. No
code fires attack or judge events yet.

## Decision

Only the existing reviewer schema changes. Findings count as important and block the run; notes count as nits and are
reported to the owner without a fix round. `pre_existing` is a new optional severity that does not block. `OutputParser`
validates it. Attack and judge schemas are left for a later task, once code fires those events.

## Consequences

Good: `GateFix`, the `REJECTED.md` text and `ParkEvidenceCollector` keep working; no schema is built for a state nothing
reaches.

Bad: severity lives next to the blocker/major/minor severity of ADR 0029, so a reader must know that blocking comes from
the findings/notes split, not from a single field. The attack and judge roles still need this work.

## Alternatives considered

- Add the field to the reviewer, attack and judge schemas at once: rejected, nothing triggers attack or judge yet.
- Replace the findings/notes split with one severity field: rejected, it would break `GateFix`, `REJECTED.md` and
  `ParkEvidenceCollector`.
