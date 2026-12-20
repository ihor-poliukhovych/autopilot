# 0225. A scheduled job that cannot open the workspace leaves a failure file

## Status

accepted

## Date

2026-12-17

## Context

Task 697: scheduled jobs start the `autopilot` program whose path was current when the job was written. After
`autopilot update` a job can start an older build, which refuses a workspace database that has a newer migration. That
run fails before it can record anything: the database is the thing that does not open. Nothing showed it, only the
scheduler's exit code. Different Autopilot versions write and read the same workspace, so what a failed start leaves
behind is a contract between versions, and an old build must write it in the form a new build reads.

## Decision

A job the scheduler starts that cannot open the workspace writes one small JSON file, never a database row, and exits
with a failure.

- **Where:** `<workspace>/schedules/<project key>/<job id>.last-failure.json`.
- **Fields** (camelCase): `at` (ISO 8601 time, UTC), `version` (the Autopilot build that failed), `message` (the reason).
  A reader ignores fields it does not know and a file it cannot read.
- **Job ids:** a prompt schedule uses its own id (`^[a-z0-9][a-z0-9-]*$`). The night-plan jobs use ids that start with an
  underscore, so they never clash: `_pool` (`pool run --scheduled`), `_resume` (`pool run --resume-limit`),
  `_catch-up` (`schedule catch-up`) and `_keeper` (`kb keeper --trigger daily`).
- **Who writes it:** each of these commands when it cannot open the workspace (`NightJobFailureFile` in the CLI; `schedule
  catch-up` is only started by the scheduler, so it always writes), and `schedule run --scheduled` for a prompt schedule.
  A run started by a person writes none. A marker that cannot be written never hides the original error.
- **Who clears it:** the next run of the same job that gets as far as opening the workspace deletes the file.
- **Who reads it:** the Automations page (a prompt schedule shows a failed run with the reason when the file is newer than
  its last run; the night schedule row lists the files of the night jobs newer than its last recorded start), the Inbox
  (one `schedule` item per file, naming the job, the time, the version and the reason, gone when the file is cleared),
  and `doctor` (one failed "scheduled run" line per file).

`doctor` and `update` also find scheduled jobs whose program is older than this install and print the fix (task 697).

## Consequences

Good: a stale job is visible in the places a person looks, with the reason, even when the database cannot be used. The
file format is small and stable, so an old build can write it.

Bad: a second place besides the database holds run state; a file whose job is removed stays until a person deletes it
or the id runs again. A job that cannot even start (the program is missing) leaves nothing; `doctor` reports that case.

## Alternatives considered

- A row in the workspace database: it is the database that does not open, and an old build cannot write a newer schema.
- Only a doctor line: nobody runs `doctor` after an unnoticed failure.
- Rewriting the job's path on `update`: `update` did not write the jobs, and the path may be a copy a person keeps on purpose.
