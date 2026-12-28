# 0293. A restarted pool is started by a checked script in the workspace, never by a command line

## Status

accepted

## Date

2026-12-28

## Context

`autopilot update --wait`, `--force` and Update on the site end the pool runs and start them again with the recorded
command line, not with the environment of the shell that started them. A pool started through a script that sets
variables (a test database, a test filter) came back without them, and the gate failed tasks whose code was right (issue #936,
task 1240). The environment cannot be stored: its values may be secrets, and Autopilot never writes them to a file, a log or the
database.

## Decision

- A project setting `pool.startCommand` names a **script**, as a path relative to the project's folder in the Autopilot
  workspace (`Workspace.ProjectFolder(key)`). It is never a free command line, and never a path in the repository: agents write
  to the repository, so a task could change a script there and have it run outside the sandbox.
- An absolute path, a path with `..`, and a file or link that resolves outside the project's workspace folder are refused.
  The path is checked again right before every start (`PoolStartScript`).
- With a valid script, every restart that Autopilot does itself launches it with the repository folder as working directory,
  instead of the recorded `pool run`. On Windows the helper script starts it by its quoted path.
- **No fallback.** When the script is missing or refused, the pool is not started with the plain `pool run`: it stays stopped,
  and the output and `pool-update.log` name the project, say why and say how to start it by hand.
- Without the setting the pool restarts as before, and the output names the project and says it was started without the
  environment of the earlier run, with the command to start it by hand.
- Values of environment variables are never stored or printed.

## Consequences

Good: a pool keeps the environment its owner chose, and the script cannot be changed by an agent. Bad: the owner must write
and place the script once; a script in the repository is not accepted. On Windows the helper script cannot check the path
again at the moment it starts the script; the check is made when the helper is written and again when the pause is lifted.

## Alternatives considered

- Store the environment of the run: rejected, it would put secrets in the database.
- A free command line in the setting: rejected, it is code from a file that tools and tasks may reach.
- A script in the repository: rejected, agents write there.
- Fall back to the plain `pool run` when the script is refused: rejected, it hides the lost environment, the very fault of the issue.
