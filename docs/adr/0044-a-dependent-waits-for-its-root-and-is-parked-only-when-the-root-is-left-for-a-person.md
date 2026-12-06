# 0044. A dependent waits for its root and is parked only when the root is left for a person

## Status

accepted

## Date

2026-12-05

## Context

Task 746. In one week of pool data 97 distinct tasks (193 park events) were parked because a task they depend on
(`depends-on:<id>`) did not finish: the biggest single cause of parks. A dependent was parked as soon as its dependency
failed in the run, even when Autopilot mode's re-check would put that dependency back a few minutes later. Dependents
came back only after the root merged, at most twice a day, and each put-back used one of the master's decisions.

Two gaps let tasks start too early: a dependent parked in a run was not counted as failed, so its own dependent (the
grandchild) started without it; and a dependency parked in an earlier run counted as done because it was not in the
current run.

Conductor (conductor-oss/conductor) lets a JOIN react to a failed branch only after the decider has handled that
failure: a dependent never fails before its root.

## Decision

- A dependency holds a task back while it is queued, running or parked, in this run or an earlier one. Only a
  dependency the pool does not hold (it merged, or the pool never had it) counts as done.
- A parked dependency is followed to its root through the dependents already parked behind a root
  (`DependencyParked`, whose reason names the root first: "task <root> was not completed and is left for a person").
- While the re-check may still put the root back (`PoolParkedRecheck.MayPutBack`: Autopilot mode is on and the park's
  kind, its extra attempt, its one infrastructure retry and the master's review still allow it), the dependent waits
  in the queue with the `depends-on` waiting reason. It is not parked, and the end of a run does not park it as a
  dependency cycle; the run asks the re-check once whether the root can come back now.
- When the root is left for a person (needs-human, rejected, or a park the re-check will not put back), the dependent
  is parked with `DependencyParked` and the root, and its own dependents follow with the same root.
- When the root merges (or a person closes it), the re-check puts the dependents back by code, with the answer
  `RootMergedAnswer`. Such a put-back counts against neither the daily cap of put-backs nor the master's decision
  limit, and other put-backs do not count it either.

## Consequences

Good: a root fixed by a retry or by the re-check takes its dependents with it instead of parking them; a grandchild
never starts before its parent merged; a person sees one root to fix, and the chain comes back on its own when it merges.

Bad: a dependent of a root parked as not ready can wait in the queue for a long time instead of showing as parked. A
dependency that is open but was never in the pool still counts as done, as before, because the pool cannot tell it
from one done outside the pool.

## Alternatives considered

- Keep parking at once and put dependents back faster: still parks 97 tasks a week and spends master decisions.
- Store the root in its own column: the park's reason already carries it in a fixed form that the page reads
  (`ParkCodes.DependencyOf`), and a column would need a migration for no new behaviour.
