# 0204. A task put into the pool starts a run when none is alive

## Status

accepted

## Date

2026-12-16

## Context

In Autopilot mode the GitHub and Azure DevOps intake queue agent-ready tasks, and the pool master puts them into the pool.
Nothing then started a pool run for them: a run ends when its queue is empty, and the next one began only by a click or at
the project's scheduled time. A task queued in the morning waited for the next night even when no run was going and the
subscription had room (issue 667). The stop time of a scheduled run is a time of day tied to its own start (22:00 until
06:00), so reusing the schedule's window as a window to start in would keep a morning task waiting, which is the case to fix.

## Decision

When a task is put into the pool by the intake (the pool master's decision or `autoQueue`) or by a person in the web UI, and
the workspace is in Autopilot mode, `pool.autoStart` is on (default true), the pool has a task, no pool run is alive and the
pool is not paused, a pool run starts at once as a detached `pool run --unattended` process.

- The run takes the limit and the stop time of the project's stored schedule. The stop time is its next occurrence: a run
  started at 10:00 under a schedule that stops at 06:00 stops at 06:00 the next day (`pool run --until` already reads it so).
  Without a schedule the pool defaults apply (no limit, no stop time). The budget and usage-limit rules are the pool's own.
- A run that is alive is never joined or doubled: the check uses the same alive rule as the pool pages (heartbeat and project
  lease, ADR 0193), and the run takes the project lock itself, so a second start that races the first is refused there.
  An ended usage-limit pause does not block; a person's pause or a pause that has not ended does.
- The run says what started it: the hidden option `pool run --started-by "<text>"` records an `AutoStart` event with the text
  ("auto-start after task N was queued") in the run's timeline, and the pool status view shows it as `startedBy`.
- Only the queue-in events above start a run. Tasks that return to the pool (an answered question, a put-back task) do not,
  so a pool that ended with held tasks is not started again in a loop.

## Consequences

Good: a task queued in the morning is worked on in the morning, under the limits the person already set for the night run.

Bad: a run can start at any hour and spend the subscription; the setting `pool.autoStart` turns it off, and without Autopilot
mode nothing changes. The intake's own process starts the run, so one that cannot start it leaves the task queued for the
next run, and says so in its report.

## Alternatives considered

Default off: nothing would spend the subscription until a person turns it on. Rejected: Autopilot mode is already the consent,
and an off default would leave the issue as it was for everyone who does not read the settings.

Start only inside the scheduled window: a morning task would still wait for the night. Rejected for the same reason.

A background watcher that starts a run whenever the pool is not empty and idle: it would restart runs for tasks that are held
on purpose (parked, waiting for a person, review limit) in a loop. Rejected in favour of starting on the queue-in event.
