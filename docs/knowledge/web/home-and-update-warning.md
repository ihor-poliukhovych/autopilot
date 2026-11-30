# The home page and the Update warning

- `#/` and `#/projects` open the Projects page. The workspace "Needs you" list is `#/needs` (`js/home.js`),
  linked from the Projects page (D-057). Routes are parsed in `js/routes.js`.
- Update while work runs: `UpdateGuard.Busy` finds runs, jobs and pool heartbeats. The UI warns and offers
  **Continue anyway** (`force: true`); the CLI refuses. Continuing does not stop the running work, so a locked
  program file can make the install fail. See `docs/UPDATE.md`.
