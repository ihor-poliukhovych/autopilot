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

- A project setting `pool.startCommand` names a **script**: the plain name of a regular file, not a link, directly in the
  project's folder in the Autopilot workspace (`Workspace.ProjectFolder(key)`). No separators, no command line. The folder
  itself may be a link. Any I/O error refuses. One strict rule was chosen over following links and allowing subfolders: the
  subfolders are filled by other parts of Autopilot, and a chain of links is easy to get wrong.
- On Unix the file must be executable and the interpreter of its `#!` line must exist; on Windows it is `.cmd`, `.bat` or `.exe`.
- A repository cannot set it: `project add` and `project import-local` drop the key from the repository's settings and say so.
- Every start Autopilot makes by itself (update, auto-start, watchdog) launches the checked script in the repository folder
  instead of `pool run`. The check is made again right before every start (`PoolStartScript`, `PoolScriptStarter`), and a
  claim in the workspace database keeps two starters from launching it twice.
- The self-update starts the new build's program, which a person's script does not, so it starts no pool that has a script.
- When the settings cannot be read, that start is skipped and logged, and no pause is stored: a file that is unreadable for a
  moment must not stop a pool until a person looks.
- **No fallback.** When the script is refused, cannot be launched, or exits with an error within three seconds before any pool
  run, the pool is held paused with a reason that starts with
  `Not started automatically:`. Automatic and scheduled starts leave that pause alone; a person's run, Resume or Pause
  replaces it. A pause a person set is never lifted or overwritten by it, also a plain Pause made while an update waits: the
  update notes that the pause is its own, and a person's Pause removes the note.
- The script's output goes nowhere (a pipe to the caller would break when the caller exits, a log could keep secrets). On
  Windows it gets `NoDefaultCurrentDirectoryInExePath=1`, because its current folder is the repository.
- Without the setting the pool restarts as before, and the output says it was started without the environment of the earlier
  run.
- Values of environment variables are never stored or printed.

## Consequences

Good: a pool keeps the environment its owner chose, and a task cannot choose or change the script through the repository.
Bad: the owner writes and places the script once, and reads its output only if the script keeps it.

Not covered: whoever can write to the project's folder can change the script, also between the check and the start; a
scheduled start, a usage-limit restart, the Run button and a manual `pool run` do not use the script; the earlier run's
limit, stop time, release and integration branch are not passed to it; the Windows update helper starts the script after the
check was made; on Linux the script inherits an ignored `SIGPIPE`.

Two updates can overlap (two terminals, the CLI beside the site or the self-update). The note of an update's pause names
every update that holds it, and only the last one to end lifts it and starts the pool; the next update frees the pause of an
update that is gone (it does not start a pool that had already ended). Not covered: an update that failed with an error inside
a process that goes on (the site) still counts as holding until that process ends or updates again; a process id that was
given to another program keeps a crashed update's hold; on Windows the update helper of one update can start the pool while
another one that began after it still waits; an
update that begins after the pool has already ended does not hold it, so the end of an earlier one can start the pool under it
(as before); on Windows, when the other update ends while this one installs, the pool is not among the helper's starts and the
log says to start it by hand.

## Alternatives considered

- Store the environment of the run: rejected, it would put secrets in the database.
- A free command line in the setting: rejected, it is code from a file that tools and tasks may reach.
- A script in the repository: rejected, agents write there.
- Fall back to the plain `pool run` when the script is refused: rejected, it hides the lost environment, the very fault of the issue.
