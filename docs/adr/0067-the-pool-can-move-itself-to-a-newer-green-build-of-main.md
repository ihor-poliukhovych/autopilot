# 0067. The pool can move itself to a newer green build of main

## Status

proposed

## Date

2026-12-06

## Context

Fixes to Autopilot land in `main`, often made by the pool, but the running pool keeps its old build until a person
publishes a new `app-<sha>` folder, stops the pool, starts pool and UI from it and runs `schedule on` for every
schedule. Seven fix PRs sat in `main` unused. Doing it wrongly is costly: the exe of a running build is locked, a
build with a database migration makes an older process die on the shared workspace database (so old and new must
never run together), and a bad build must not leave the pool off.

## Decision

- `pool.selfUpdate` (workspace setting, **off by default**; `autopilot pool self-update --on|--off`).
- `autopilot pool self-update` (run from a schedule or a terminal, not from the UI: the update stops the UI) does one
  update, or `--check` only says whether one would run. Order: fetch `origin/main`; skip when it is the running build
  or the commit failed before; the CI of the commit must be green (`gh`), or, when CI is unknown, a local build and
  `dotnet test --filter Category!=E2E` must pass; publish a detached worktree of the commit into `app-<sha>` next to
  the running build (never into an existing folder; the running folder is never touched); pause the pools and wait
  for the tasks to finish, then, after a timeout, "pause now" which saves the work (D-059); stop the UI; start pool
  and UI from the new folder with the same start mechanism as the start scripts (a cmd script through WMI
  `Win32_Process.Create`, outside the app container); wait up to five minutes for the new pool to beat and the UI to
  answer; only then re-install the OS job of every enabled prompt schedule for the new exe, lift the pause the update
  made, and write a pool event.
- Not healthy and the commit has **no new migration**: stop the new processes and start the old build again. One
  Inbox item says it was rolled back; the commit is not tried again.
- Not healthy and the commit **has a migration** (a higher number in `src/Autopilot.Core/Workspace/Migrations` than
  the running build knows): the old build cannot open the database, so there is no way back. The update stops, the
  pool stays paused, and one Inbox item tells a person. It never loops.
- State, the log and the one alert are files in `<workspace>/self-update` (`state.json`, `self-update.log`,
  `alert.txt`), not database rows, because an older build cannot open a database a newer one migrated. A phase
  `Building`, `Stopping` or `Starting` younger than six hours blocks a second update. The alert blocks the next run
  until `autopilot pool self-update --clear`.

## Alternatives considered

- Let the pool process replace itself: its own exe is locked and it cannot stop its tasks and itself in one step. A
  separate short-lived command does the switch.
- Keep the state in the database: an older build cannot open a database a newer one migrated, so state and alert are files.
- Always roll back: impossible after a migration, so that case stops and asks a person.

## Consequences

Good: fixes merged to `main` take effect without a person, and a bad build costs at most one stopped pool and one Inbox
item. Bad: the pool is stopped for the duration of the longest running task, and a migrating build that fails leaves it
stopped. After a migration the old updater cannot read the beats, so health there is the new pool's process alive plus
the UI answering. Nothing triggers the command by itself yet: it is a command for a schedule (a follow-up may start it
from the pool loop).
