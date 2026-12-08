# 0116. `intake.github.autoQueue` is a per-source key that does not use the project-level `autoQueue`

## Status

accepted

## Date

2026-12-08

## Context

ADR 0110, section 5, sets `intake.github.autoQueue` (`off`, `agent-ready`, `master`) and says the top-level `autoQueue`
(`enabled`, `maxRisk`) becomes a project-wide guard. That top-level setting is parsed but used nowhere. Task 902 builds the
GitHub half; the owner decided (2026-12-08) to keep the per-source key apart from the unused top-level one. The Azure
DevOps import is a later follow-up.

## Decision

This narrows section 5 of ADR 0110; the rest stands.

- `intake.github.autoQueue` is `off`, `agent-ready` or `master`. An absent key behaves as `master` (today's behaviour), so
  nothing changes until it is set; Settings shows the value in effect.
- `agent-ready`: every task the triage found agent-ready and not stale joins the end of the pool, without a model run. An
  `intake-entry` decision is recorded, so Undo works and a task a person took out is not put back. A parked task is not queued.
- `off`: nothing is queued, whatever the triage says. `master`: as in ADR 0101.
- The top-level `autoQueue` (`enabled`, `maxRisk`) is not a guard and is not read by this key. The risk ceiling is not
  applied: `agent-ready` is the triage verdict that a brief can ship alone.
- The run summary names the queued task numbers and says why the others were not queued.

## Consequences

Good: one explicit key, no hidden second switch; the Settings value is the whole truth.

Bad: no risk ceiling for `agent-ready`; a person who wants one uses `master`.

## Alternatives considered

Guard by the top-level `autoQueue` (ADR 0110 as written): two switches for one effect, and the top-level one is unused.
