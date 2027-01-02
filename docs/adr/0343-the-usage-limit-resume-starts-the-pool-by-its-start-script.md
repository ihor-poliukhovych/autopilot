# 0343. The usage-limit resume starts the pool by its start script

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
  folder and does not run the pool in its own process. The script start takes down the usage-limit pause and the scheduled resume job
  before the script is launched, so the script's plain `pool run` is not held by the old pause and the job starts no second run.
- A refused script, or one that exits with an error within three seconds before a pool run, does not fall back to a plain run. The pool
  is held paused with `Not started automatically:`, the resume job is removed and the output names the reason.
- `AlreadyStarting` starts no second run. `Skipped` (settings unreadable) starts nothing and stores no pause.
- Without the setting the resume runs the pool as before and prints that it started without the environment of the earlier run and
  that `pool.startCommand` keeps it.
- No environment variable name or value is stored, logged or printed. Nothing is recorded about the earlier run's environment, and no
  check is loosened. Going back to the plain resume means clearing `pool.startCommand`.

## Alternatives considered

- Store the names of the earlier run's variables and warn when one is missing: stores environment data, which we refuse to do.
- A switch that turns the automatic resume off: leaves a paused pool that nobody restarts.

## Consequences

A project that starts its pool from a script of its own sets `pool.startCommand` once and every automatic start, the resume included,
uses it. A project without the setting gets a visible line instead of a silent difference.
