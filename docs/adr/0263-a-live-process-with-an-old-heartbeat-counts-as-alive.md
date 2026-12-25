# 0263. A live process with an old heartbeat counts as alive

## Status

accepted

## Date

2026-12-25

## Context

Issue #897 (task 1206): a pool run that had worked for hours stopped moving its heartbeat while its process, and two agent
processes, were alive. `pool status` said "not running" and marked the running task interrupted, and a later start wrote
"start after an unclean stop" and took the run for dead. Two runs on one project do more harm than a hung run that waits for
someone to stop it.

## Decision

A hung loop is still detected, but a run whose process lives is shown and not recovered. This replaces that one rule of
[0160](0160-a-pool-that-stops-uncleanly-leaves-a-line-and-a-heartbeat-of-its-own.md): a hung loop is found dead.

- The heartbeat timer keeps the condition of 0160: it beats only while the run loop beat within the stale window or a child
  process of the run is alive. A failed write (`SqliteException`, `IOException`) does not end the timer: it writes one line to
  `out/pool.log`, at most one per tick, and the next tick tries again. So a hung loop with no child gets an old heartbeat.
- A run whose recorded process is alive, and started before its last recorded beat (so a reused process id does not count), is
  alive even when the beat is older than the stale window. `PoolStateStore.IsRunAlive`, `ReleaseDead`, `pool status` (CLI and
  web), the watchdog, the auto-start and the locks all use this rule. `ReleaseDead` leaves its slots, task locks and project
  lock alone and writes no unclean-stop line.
- `pool status` says "the process is alive but its heartbeat is old" with the last heartbeat time and does not mark its tasks
  interrupted. A second `pool run` is refused with a message that names both facts. The watchdog writes one `pool.log` line
  per run, and the auto-start says the same.
- A live process id that started after the beat is a reused id: the run is dead as before. So is a process whose start time
  cannot be read, because a reused id of another user's process would otherwise block the project for as long as it lives.

## Consequences

Good: a slow or failing heartbeat write cannot make a live run look dead or let a second run start beside it.

Bad: a truly hung run is shown but not recovered by itself; a person has to stop the process. A run of another user, whose
start time cannot be read, is still taken for dead when its beat is old.

## Alternatives considered

Keeping 0160 and only logging the failed write: rejected, the issue shows a live run taken for dead for a cause that is not
known. Beating for the whole run, whether the loop turns or not: rejected, a hung loop would then never be seen.
