# 0262. The gate test step is a shared machine resource with a limit

## Status

accepted (the agents' own full test runs are limited too since [0343](0343-a-full-test-run-of-an-agent-takes-a-test-slot-of-the-machine.md))

## Date

2026-12-24

## Context

Each gate runs its test projects at the same time, up to one per processor (`GateFactsCollector.MaxParallelTestProjects`). When
two or three gates ran together on 23 Dec 2026 (tasks 1189, 1190, 1191), the machine was overloaded: test steps that take 10 to
24 minutes alone took 85 to 94 minutes, an unrelated base test failed under the load, and one small task spent more than 8 hours
in its gates. The resource gate holds new pool slots but not gates that already run.

## Decision

- A new setting `gate.maxConcurrentTestSteps` (default 1, at least 1; `ConfigLoader` refuses a lower value) caps how many gate
  test steps run at once.
- The limit holds over every pool that uses the same workspace folder. A slot is a file `gate-test-slots/slot-<n>.lock` in that
  folder, held open with no sharing (`FileShare.None`; on Linux and macOS .NET takes an advisory lock, which is enough between
  Autopilot processes). The operating system frees it when its process ends, however it ends, so nothing guesses from a time or
  a process id whether a lock is stale.
- Pools whose limits differ: a pool with limit N uses only the slots 1 to N and takes the highest free one first. So the machine
  runs at most as many test steps as the highest limit, and a pool with limit 1 starts only when slot 1 is free.
- A gate takes a slot (`GateTestSlots`) before its first test step: the head test step, the base test run, the filtered base run
  and the run of the new tests on the base. Its own test projects still run in parallel inside the slot. Build and setup are not
  limited.
- One build-and-test run keeps its slot until it ends, so the always-run tests and the full test step that follows them do not
  queue twice. A gate releases it between the branch and the base: the base is built in between, and it may wait for another
  gate that runs the same base and needs a slot itself. Keeping the slot through that wait would stop both gates for ever.
- Gates of one process start in the order they asked. Between processes no order is promised. A waiting process holds
  `turn.lock` while it looks for a free slot, so another process cannot take a slot around it, and a process that waited looks
  again only after the others had time to. A pool with a short queue is therefore not starved by one with a long queue. With
  three or more waiting processes the next one is whichever looks first. While a pool with a lower limit holds the turn, others
  wait even if a higher slot is free.
- A gate that has to wait writes `<label> test waiting for another gate's tests` to `gate-progress.txt`, and its pool slot shows
  `waits for a test slot`. The slot is released when the run ends, fails, times out or is cancelled; a cancelled waiter leaves
  the queue.
- The wait is not the task's time. The timer of a test command starts after the slot is taken, and the wait is recorded like the
  wait for another task's base run (ADR 0052), so it does not count against the task's hours.
- When the slot folder cannot be used, the gate writes one line and the limit of its own process holds. It never blocks a gate.
- The slow-step line with the machine's CPU and memory (task 1189) stays as it is.

## Consequences

- With the default, concurrent gates run their tests one after the other. Known: on 23 Dec 2026 test steps that ran at the same
  time took 85 to 94 minutes, against 10 to 24 minutes alone. Not measured: whether running them one after the other finishes
  all of them sooner. Where two test steps do not slow each other, one after the other can take up to twice as long.
- A machine with room can set 2 or more.
- Pools of different workspace folders, projects without a workspace (their limit holds inside their process), `doctor`, the
  checks after a slice or a fix, the build and test of an integration branch and the agents' own test runs are not limited.
- On a file system that does not support locks, processes do not see each other's slots.

## Alternatives considered

- Scale the number of parallel test projects per gate down when another gate runs: it keeps all gates slow and the limit moves
  with the number of gates.
- A limit inside one pool process only: each project runs its own pool process, so pools of two projects would still overload the
  machine.
- A named mutex or semaphore: named semaphores exist on Windows only.
