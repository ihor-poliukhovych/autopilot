# 0116. `intake.github.autoQueue` is a per-source key; the project-level `autoQueue` guards it

## Status

accepted

## Date

2026-12-08

## Context

ADR 0110, section 5, sets `intake.github.autoQueue` (`off`, `agent-ready`, `master`) and makes the top-level `autoQueue`
(`enabled`, `maxRisk`) the project-wide guard. That top-level setting was parsed but used nowhere. Task 902 builds the
GitHub half; the Azure DevOps import is a later follow-up. The owner's "keep the per-source key apart" means two separate
keys, not ignoring the project-level one.

## Decision

This implements section 5 of ADR 0110 as written; it adds no new rule.

- `intake.github.autoQueue` is `off`, `agent-ready` or `master`. An absent key behaves as `master` (today's behaviour), so
  nothing changes until it is set; Settings shows the value in effect.
- `agent-ready`: a task the triage found agent-ready (not stale) joins the end of the pool, without a model run, when the
  top-level `autoQueue.enabled` is true and the task's triage risk is at most `autoQueue.maxRisk`. An `intake-entry`
  decision is recorded, so Undo works and a task a person took out is not put back. A parked task is not queued.
- While `autoQueue.enabled` is false, `agent-ready` queues nothing and the run summary says so. A task above `maxRisk` is
  not queued and the summary names it with its risk.
- `off`: nothing is queued. `master`: as in ADR 0101; the top-level guard does not apply to it.
- The run summary names the queued task numbers and says why the others were not queued.

## Consequences

Good: one project-wide switch and ceiling for everything that queues by itself; the per-source key picks the way.

Bad: `agent-ready` does nothing until the top-level `autoQueue.enabled` is switched on, which the summary says.

## Alternatives considered

Ignore the top-level `autoQueue`: no ceiling and a second unused setting. Rejected by the master.
