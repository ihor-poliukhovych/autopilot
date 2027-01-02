# 0344. The usage-limit resume starts the pool by its start script

## Status

accepted

## Date

2027-01-02

## Context

ADR 0293 says a restarted pool is started by the checked script `pool.startCommand`, so that the environment a script sets for the
checks (a test database, for example) is there again. It names the update, the auto-start and the watchdog. The resume after a usage
limit (`pool run --unattended --resume-limit`, started by the scheduler) was not among them: cron started a plain pool run without
the variables of the stopped run, and every test that needs them failed at the gate (issue #1186).

## Decision

This extends ADR 0293 to the usage-limit resume. ADR 0293 itself is not changed.

- When the limit has reset and the project sets `pool.startCommand`, the resume calls `PoolScriptStarter.TryStart` in the repository
  folder and does not run the pool in its own process. The usage-limit pause and the scheduled resume job stay as they are:
  the time of the pause has passed, and such a pause holds no run.
- The script's own `pool run` lifts the passed pause when it starts. The job then finds no limit pause the next day and removes
  itself; a new usage limit replaces it under the same name. A script that dies after the three seconds of the start check and before
  its run leaves pause and job, so the job tries again the next day.
- A refused script, or one that exits with an error within three seconds before a pool run, does not fall back to a plain run. The pool
  is held paused with `Not started automatically:`, the resume job is removed and the output names the reason.
  When the job cannot be removed, the output says so; it finds no limit pause at its next run and removes itself.
- `AlreadyStarting` starts no second run and changes nothing. `Skipped` (settings unreadable) starts nothing and stores no pause; the
  reason goes to the failure file of the resume job (ADR 0225), which the Inbox shows until the next run of the job.
- The script gets no arguments, so the `--limit`, `--until` and `--release` of the stopped run are not passed on, and the output names
  the ones that were set. The script must call `pool run --unattended`: only an unattended run schedules a start at the next limit.
- Without the setting the resume runs the pool as before and prints that it started without the environment of the earlier run and
  that `pool.startCommand` keeps it.
- No environment variable name or value is stored, logged or printed. Nothing is recorded about the earlier run's environment, and no
  check is loosened. Going back to the plain resume means clearing `pool.startCommand`.

## Alternatives considered

- Store the names of the earlier run's variables and warn when one is missing: stores environment data, which we refuse to do.
- Lift the pause and remove the job before the launch: when the removal fails or the script dies before its run, nothing starts the
  pool again.
- A switch that turns the automatic resume off: leaves a paused pool that nobody restarts.

## Consequences

A project that starts its pool from a script of its own sets `pool.startCommand` once and every automatic start, the resume included,
uses it. A project without the setting gets a visible line instead of a silent difference.
A script that fails late is tried once a day, at the time of the job, with no message of its own.
