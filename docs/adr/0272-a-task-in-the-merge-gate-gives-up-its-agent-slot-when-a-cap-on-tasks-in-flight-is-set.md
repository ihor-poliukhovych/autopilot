# 0272. A task in the merge gate gives up its agent slot when a cap on tasks in flight is set

## Status

accepted

## Date

2026-12-26

## Context

Issue #915. A task keeps its pool slot through the whole merge gate. On 11-25 December the slot time of this repository was
mostly gate: 213 hours of gate and gate waits against 27 hours of implementer and 14 hours of reviewer. 76 of 89 merged tasks
waited for a slot, median 124 minutes. Since ADR 0262 the gate's test step is limited machine-wide
(`gate.maxConcurrentTestSteps`), so a gate that waits for its turn would hold a slot and do nothing.

## Decision

- A new per-project setting `pool.maxTasksInFlight` (int, default 0; a negative value is a config problem).
- **0 is off.** A task keeps its slot through the gate exactly as before; nothing else changes.
- **Above 0** the slots count agent steps only. A task whose stage is the gate (`PoolStages.Approve`) holds no slot: the slot row
  stays "running" but its detail reads `in the gate, no slot` (`PoolSlot.InGate`), and the next queued task may start.
- The cap counts the tasks in flight: those holding a slot and those in the gate. At the cap no new task starts, even when a
  slot is free. The task stays queued (never parked) with a wait text that names `pool.maxTasksInFlight`
  (`PoolWaiting.InFlightLimitText`, group Pool, code `in-flight-limit`).
- **A fix round gets a slot before new tasks.** The gate asks the pool for a slot before the implementer of a fix round
  (`AutopilotPipeline.SlotWaiter`, `PoolRunner.ResumeSlotAsync`). The loop gives slots to these tasks, oldest first, before it
  looks at the queue. Any other stage after the gate (review, merge, a new attempt) takes the slot back without waiting.
- The Pool page and `pool status` list tasks in the gate apart from the slots; a gate task does not count in the slot tile.
- **It needs the gate limit.** The gate's machine-wide test limit (ADR 0262, `gate.maxConcurrentTestSteps`, at least 1) is what
  bounds the load of the tasks that left their slots. In this code that limit is always on (the setting cannot be 0), so the
  cap needs nothing else; if the limit ever gets an off value, `pool.maxTasksInFlight` must then change nothing and say so.
- The gate, the merge order, serial paths, dependency holds and the CPU and memory limits are unchanged. The machine load check
  still looks at every running task, in the gate or not.

## Consequences

Good: a queued task can have its code and review ready while earlier gates run, which should cut the wait for a slot. The cap
bounds the branches that pile up.

Bad: more open branches can mean more conflicts and more gate reruns. A fix round can wait for a slot while other tasks work.
With the cap and a slot count both small, a task in the gate that needs a fix round can wait behind running agents.

## Alternatives considered

- Free the slot for everyone: gate tasks would pile up without a bound; hence an opt-in cap.
- Make the gate wait for a slot at its start: the slot is what the change gives away.
- A separate setting for the gate limit check: ADR 0262 already bounds the tests; one more switch adds nothing.
