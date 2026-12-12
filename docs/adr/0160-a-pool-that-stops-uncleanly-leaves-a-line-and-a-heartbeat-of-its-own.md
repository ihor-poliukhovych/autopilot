# 0160. A pool that stops uncleanly leaves a line, and its heartbeat has a timer of its own

## Status

accepted

## Date

2026-12-12

## Context

Task 1001: two pool slots stopped together inside the gate test step and about 80 minutes of gate work was lost. Nothing recorded
why, and `pool status` could not tell a pool that is not running from one that runs with nothing to do. The heartbeat was written
only when the run's loop turned, and the gate's head tests ran again from the start after every interruption.

## Decision

- The first look that finds a dead run (the next pool start, `pool status`, or the web UI) appends one line to `out/pool.log` of
  the project: the time of the last heartbeat, the slots that were running with their stage and gate step, and the reason when it
  is known (a note an update left before it stopped the run, a usage-limit pause, a restart of the machine). The reason is also
  shown next to `interrupted` in `pool status`.
- The heartbeat is written by a timer of its own, at least every 5 seconds apart, only while there is evidence of life (the run loop beat within the stale window, or a child process of the run is alive), so a long silent step of a live run never
  makes it look dead and a hung loop with no child left still does.
- The gate stores the result of its head tests with the head commit. When a gate starts again for the same head commit, and that
  result passed, the head build and tests are not run again and the gate log says `reused`. A failed head result is not reused.
- `pool status` says whether a pool run is alive and when it last beat ("running with no work in a slot" against "not running").

## Consequences

Good: a lost run leaves a cause or says that it is not known; resuming after finished tests costs no test time.

Bad: the reuse covers the full gate scope only; the affected scope runs the head again. An exit code of a process that nobody
observed stays unknown.

## Alternatives considered

Reusing a failed head result too: rejected, the reruns of flaky tests need a new run. Keeping the beat in the loop only: rejected,
it is the thing that made a silent step look dead.
