# The home page and the Update warning

- `#/` and `#/projects` open the Projects page. The workspace "Needs you" list is `#/needs` (`js/home.js`),
  linked from the Projects page (D-057). Routes are parsed in `js/routes.js`.
- A stored update finding is valid only for the build that made it (`UpdateInfo.From`, D-058).
- Update while work runs (task 611): `UpdateGuard.Busy` finds runs, jobs and pool heartbeats. The popover shows
  what runs and two buttons (`mode: "wait"` pause and update when the agents finish, `mode: "stop"` stop the agents
  and update); `PoolUpdateCoordinator` (Core) pauses, waits, stops by "pause now", updates and starts the pool run again
  from the command `pool run` recorded. `POST /update/cancel` ends the wait. The CLI refuses without `--wait` or
  `--force`. See `docs/UPDATE.md`.
