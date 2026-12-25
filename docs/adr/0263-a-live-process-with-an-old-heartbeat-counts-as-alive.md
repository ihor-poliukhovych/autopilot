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

This replaces the rule of [0160](0160-a-pool-that-stops-uncleanly-leaves-a-line-and-a-heartbeat-of-its-own.md) that the heartbeat
beats only while there is evidence of life, so that a hung loop with no child left is found dead.

- The heartbeat timer beats for the whole run. A failed write (`SqliteException`, `IOException`) writes one line to `out/pool.log`
  naming the failure and is tried again at the next tick; it never ends the beating.
- A run whose recorded process is alive, and started before its last recorded beat (so a reused process id does not count), is
  alive even when the beat is older than the stale window. `PoolStateStore.IsRunAlive`, `ReleaseDead`, `pool status` (CLI and web),
  the watchdog and the project run lock all use this rule. `ReleaseDead` leaves its slots, task locks and project lock alone and
  writes no unclean-stop line.
- `pool status` says "the process is alive but its heartbeat is old" with the last heartbeat time and does not mark its tasks
  interrupted. A second `pool run` is refused with a message that names both facts. A person stops the process to start a new run.
- A live process id that started after the beat is a reused id: the run is dead as before.

## Consequences

Good: a slow or failing heartbeat write cannot make a live run look dead or let a second run start beside it.

Bad: a truly hung run is not recovered by itself; a person has to stop the process.

## Alternatives considered

Keeping 0160 and only logging the failed write: rejected, the issue shows a live run taken for dead for other causes too.
