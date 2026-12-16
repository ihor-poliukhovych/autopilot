# 0193. Pool locks are leases, and a multi-statement state change runs in one transaction

## Status

accepted

## Date

2026-12-15

## Context

`PoolStateStore` changed several tables one statement at a time, so a crash between two statements left the state half-way
(a stopped run shown as running, a slot count that jumped). A lock row (`task_locks`, `project_locks`) named its holder only by
process id, and Windows reuses process ids, so a dead run could look alive for as long as a new process had the same id. See
ADR 0160 for the heartbeat.

## Decision

- A task lock and a project lock are leases: a random token and `expires_at` (migration 038). Taking a lock writes both. The
  holder renews the expiry: the pool heartbeat renews the leases of its process, and a holder that never beats (a job, a CLI
  run) renews on a timer of its own, a third of the lease apart. Release deletes the row only with the holder's token.
- A takeover is allowed when the lease ran out, the process is gone or its pool stopped beating. A lease that ran out is dead
  even when `isAlive` says the process id is alive. A row from before 038 has no lease and keeps the process-id rule.
- The lease length is the stale-after time (3 minutes by default). Tests use an injected clock.
- Every change of more than one statement in `PoolStateStore` that must stand or fall together (`ReleaseDead`, `Beat`,
  `StartTaskIdle`, `EndTaskIdle`) runs in one `BEGIN IMMEDIATE` transaction. A side effect outside the database (the
  `pool.log` line) is written after the commit. Lock takeover was already one transaction.

## Consequences

Good: a crash leaves the state before or after a change; a reused process id cannot keep a dead lock alive.

Bad: a holder that stalls for longer than the lease without its process dying loses its lock. A write transaction holds the
database's write lock for its whole length, so a change must not call another store from inside it (the task event of
`Park` is written after the commit).

## Alternatives considered

Checking the process start time instead of a lease: rejected, it needs platform code and still does not cover a hung holder.
