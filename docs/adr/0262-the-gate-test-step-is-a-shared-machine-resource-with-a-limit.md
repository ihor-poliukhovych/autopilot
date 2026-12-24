# 0262. The gate test step is a shared machine resource with a limit

## Status

accepted

## Date

2026-12-24

## Context

Each gate runs its test projects at the same time, up to one per processor (`GateFactsCollector.MaxParallelTestProjects`). When
two or three gates ran together on 23 Dec 2026 (tasks 1189, 1190, 1191), the machine was overloaded: test steps that take 10 to
24 minutes alone took 85 to 94 minutes, an unrelated base test failed under the load, and one small task spent more than 8 hours
in its gates. The resource gate holds new pool slots but not gates that already run.

## Decision

- A new setting `gate.maxConcurrentTestSteps` (default 1, at least 1; `ConfigLoader` refuses a lower value) caps how many gate
  test steps run at once in the pool process.
- A gate takes a slot (`GateTestSlots`) for the whole of one test step: the head test step, the base test run and the filtered
  base run. Its own test projects still run in parallel inside the slot. Build and setup are not limited.
- A gate that has to wait writes `<label> test waiting for another gate's tests` to `gate-progress.txt` and starts its test projects
  after a running step ends, in the order the gates asked. The slot is released when the step ends, fails, times out or is
  cancelled; a cancelled waiter leaves the queue.
- The wait is not the task's time for the command timeout: the timer of a test command starts after the slot is taken.
- The slow-step line with the machine's CPU and memory (task 1189) stays as it is.

## Consequences

- With the default, concurrent gates run their tests one after the other; each runs at its alone-speed instead of all running at
  several times that. The total is no longer, and a gate no longer hits the 30 minute command timeout because of the others.
- A machine with room can set 2 or more.
- The limit holds inside one process. Gates in separate Autopilot processes on one machine are not limited by each other.

## Alternatives considered

- Scale the number of parallel test projects per gate down when another gate runs: it keeps all gates slow and the limit moves
  with the number of gates.
- A limit shared across processes with a named mutex: not needed, the pool runs its gates in one process.
