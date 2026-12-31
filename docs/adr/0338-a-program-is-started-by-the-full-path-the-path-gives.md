# 0338. A program is started by the full path that the PATH gives

## Status

accepted

## Date

2026-12-31

## Context

Autopilot starts `git`, `gh`, `dotnet`, `crontab` and other programs by name, and so does the first word of a project's
`verify.checkCommand`. Which file a name stands for was left to .NET and the operating system, whose search also depends on
the folder of the caller. The same call could therefore give different results in two folders. `GitExecutable` (ADR 0265) and
the local `.mcp.json` (ADR 0280) already used only full paths of the PATH.

Scheduled jobs start in the workspace folder (ADR 0219). A pool run or a job started from the site or the command line started
in the repository.

## Decision

1. **One resolver.** `ProgramPath` turns a program name into a full path, and `ProcessStarter` and `ProcessRunner` use it for
   every start. It searches the folders of the PATH that are full paths, in their order; an empty or relative entry is skipped.
   The PATH is the one of the Autopilot process, also when the child gets an environment of its own.
2. **What counts as a program.** On macOS and Linux a file the user may execute. On Windows an `.exe`, first in the system
   folders and then on the PATH, as Windows itself does; when there is none, a `.com`, `.bat` or `.cmd` file that `PATHEXT`
   lists. `cmd.exe` then looks up the names in that file without the current folder, and so does every
   `cmd.exe` the batch file starts: a script of the project is named there by a relative path (`.\check.cmd`). A batch file found this way is refused when an argument has a character that `cmd.exe` would read as its own.
3. **A name with a folder in it** is used as it is written. A relative path in `verify.checkCommand` or
   `verify.deployedCommitCommand` is a file of the project folder; when it is not there, the start fails.
4. **Not found** is the same error as before (`Win32Exception`, or "Could not start ..." from the runner) and names the program.
5. **One working folder.** Pool runs and background jobs start in the workspace folder, like scheduled jobs. The project is passed
   with `--project`. A pool's start script (`pool.startCommand`, ADR 0293) still starts in the project folder.
6. **Version checks.** The add-project wizard (`python`, `uv`) and `autopilot doctor` (the tools of the stack, `git`, `claude`) ask
   a tool for its version without a shell (`ToolVersion`). They search the same folders, on Windows in the order of `cmd.exe` (folder by folder, a batch
   file counts like an `.exe`), so the version is the one the build commands get. The commands a project configures itself
   still run through the shell in the project folder and may name a script there.

## Consequences

Good: the same program is started whatever the current folder is, and a missing program is named in the message.

Bad: a tool that a person reaches only through a relative PATH entry is not found; the entry has to be a full path. A program next to
Autopilot's own executable is not found by its name alone.

Nothing is cached: each start costs a few file checks, and a changed PATH or a new installation counts at once.

The check of MCP servers in `autopilot doctor` looks a plain command name up on the PATH only, also on Windows.

## Alternatives considered

- Resolve once per process: the site runs for weeks, and a program can be moved or updated in that time.
- Search the PATH of the child's environment: .NET does not, and no caller gives a child another PATH to find a program by.
- Only change the working folder: a person also runs the command line inside a repository.
- Set `NoDefaultCurrentDirectoryInExePath` for every shell command: it would change build commands that name a script of the project.
