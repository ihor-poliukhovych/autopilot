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
- The slow-step line (`MachineSnapshot.Describe`) names each other `dotnet`/`testhost` process with its worktree, its command line
  shortened (paths cut to file names, 80 characters) and its parent process where the system lets it be read.
- The pool self-check (`PoolSelfCheck`) warns when more than 20 `dotnet`/`testhost` processes belong to no worktree, and names the first
  five. Reading is all it does.

## Consequences

Good: a finished or cut-off gate command leaves no `testhost` or build server behind, so the next command is not slowed by them, and the
next slow-step line tells an MSBuild node from a compiler server or a test host.

Bad: a build server that a command started on purpose for reuse by the next command (`dotnet build` node reuse) now ends with that
command, so the next build starts its nodes again. A process that leaves its group itself (a daemon calling `setsid`) is still not
reached on macOS and Linux. The orphan count counts every `dotnet` process without a worktree in its command line, the person's own
included; the limit of 20 keeps that quiet.

## Alternatives considered

- End `dotnet` processes by name after each command: could end a person's own or another task's processes.
- Only pass `-nodeReuse:false` and `DOTNET_CLI_USE_MSBUILD_SERVER=0` to builds: covers MSBuild only, not a test host of a cut-off run, and
  depends on every project command line.
