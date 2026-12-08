# 0127. A usage limit pauses the whole pool before any step start and does not count against the budget

## Status

accepted

## Date

2026-12-08

## Context

On 7 December one slot met the 5-hour limit ("resets 8:20pm (Europe/Warsaw)", 19:20 UTC) at 18:15. Over the next minutes
other slots failed the same way, and at 18:21 four more implementer runs started and failed within two seconds each,
an hour before the reset. Each was recorded as a started run; one task used up its budget with two such runs.

Two things were missing. First, the pause was checked only when a slot took a task, so a slot that was between steps
(triage, a retry, the master) started its Claude Code step without looking. Second, `PoolStateStore.Pause` replaced any
pause that was not a person's, so a short pause that came later (an overload, a helper failure) overwrote the usage limit
pause and its reset time. Reading the reset time itself was right: `ParseResetTime` gives 19:20 UTC for that message at
18:16 UTC. ADR 0086 already gave back the reserved run of the implementer on a usage limit, but not for a research run.

## Decision

- Every Claude Code step of the pool (triage, implement, retry, research, master) is reserved through one place. While a
  usage limit pause holds, that place refuses the step with "Paused: usage limit, resumes at HH:mm" and counts no run,
  whichever slot gets there. The pause itself is set by the failing step before it returns, so no slot can start a step
  between the failure and the pause.
- A pause that is set while a usage limit pause is active never shortens it. A later usage limit message may move the end
  later, never earlier. A usage limit pause that has ended is replaced as before. A person's pause still wins.
- A run that failed with a usage limit is given back, also for research, so it never counts in `TaskBudget`.

## Consequences

Good: one slot meeting the limit stops all new Claude Code starts at once, so no run is wasted and no task budget is
used by runs that never worked. The pause keeps the reset time of the real limit.

Bad: a step that already started in another slot still runs until it fails on its own, and a reviewer step inside a
running implementer run is not stopped by this check; it fails and gives back as before.

## Alternatives considered

- Check the pause inside each agent client: more places to keep in step, and the budget count would still be wrong.
- Cancel the running steps of the other slots when the limit is hit: it would throw away work that may still succeed.
- Only fix the overwrite: slots between steps would still start runs in the seconds before the pause is read.
