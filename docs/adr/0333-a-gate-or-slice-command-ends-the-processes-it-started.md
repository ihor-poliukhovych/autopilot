# 0333. A gate or slice command ends the processes it started

## Status

accepted

## Date

2026-12-30

## Context

Task 1264. On 26 Dec 2026 gate builds ran 2 to 4.5 times slower than their median while 69 to 84 `dotnet` processes that no worktree
owned stayed alive for over ten hours. ADR 0190 gives a whole pool run one containment (one Job Object, or one process group per
child), which is ended only when the run ends. A command that ended normally, or was cut off, could leave a build server or a test
host alive until then, and a gate that ran outside a pool run had no containment at all.

## Decision

This adds to ADR 0190; ADR 0190 itself is unchanged.

- Every command started through `ShellRunner` (the project's setup, build and test commands, the slice and conflict checks) also has a
  containment of its own, `ProcessContainment`, which lasts as long as the command.
- Windows: the command's process goes into a Job Object of its own (inside the run's job). When the command is over, by exit, timeout or
  stop, the job is terminated and closed, so the processes the command started and left behind end with it.
- macOS and Linux: the command is the leader of its process group, as before. The group is the run's containment when a pool run is
  current, else a containment of the command's own. When the command is over, what is left of the group is ended by its group id.
- Only processes inside the command's job or group are ended, by handle or group id, never by process name. A process outside it, such as
  another worktree's build or the person's own, is not reached.
- It is every command of `ShellRunner`, not only the gate's: a service the setup command starts, the sync command and a missed
  scheduled run (`schedule catch-up`) also end with their command. Setup, sync and the missed run are not for starting something that
  must keep running; start such a thing outside Autopilot.
- A command outside a pool run on Linux and macOS starts in a session of its own (`setsid`, so it leads a group), so a Ctrl+C in the
  terminal that started Autopilot no longer reaches it; the command's own end, its time limit and the stop of the caller still do.
- The slow-step line (`MachineSnapshot.Describe`) names each other `dotnet`/`testhost` process of the current user (never another user's)
  with its worktree and its parent process where the system lets it be read, and a short form of its command line: the program, the
  project or file names it names and its node mode (`MSBuild.dll /nodemode:1`, `VBCSCompiler.dll`, `build Autopilot.slnx`). Every other
  argument is left out, because an argument can hold a secret; the line goes into `slow-steps.json` and the pool events.
- The pool self-check (`PoolSelfCheck`) warns when more than 20 `dotnet`/`testhost` processes have no owner, and names the first five.
  A process has an owner when its worktree (from its command line or its working folder) exists, or its parent is alive (a node under a
  running gate build, a build with a relative path), or this cannot be read. Only a process whose parent is gone, or is the system's
  reaper (init, systemd, launchd), and that names no live worktree, is an orphan. The warning asks the person to look at the processes
  and never to end them: some may belong to a running gate or agent. Reading is all the check does.

## Consequences

Good: a finished or cut-off gate command leaves no `testhost` or build server behind, so the next command is not slowed by them, and the
next slow-step line tells an MSBuild node from a compiler server or a test host.

Bad: a build server that a command started on purpose for reuse by the next command (`dotnet build` node reuse) now ends with that
command, so the next build starts its nodes again. A process that leaves its group itself (a daemon calling `setsid`) is still not
reached on macOS and Linux. The orphan count can include a `dotnet` process of the person's own whose parent died; the limit of 20
keeps that quiet. On Windows the working folder of a process is not read, so only its command line and its parent decide there.

## Alternatives considered

- End `dotnet` processes by name after each command: could end a person's own or another task's processes.
- Only pass `-nodeReuse:false` and `DOTNET_CLI_USE_MSBUILD_SERVER=0` to builds: covers MSBuild only, not a test host of a cut-off run, and
  depends on every project command line.
