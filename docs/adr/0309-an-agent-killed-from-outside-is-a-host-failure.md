# 0309. An agent killed from outside is a host failure, and the kill is recorded

## Status

accepted

## Date

2026-12-29

## Context

In an unattended pool with two slots the agent of one task ended with exit code 137 (SIGKILL) 30 seconds after its start. Nothing
at Autopilot had ended it, and the cause is not known (memory was half free, no out-of-memory line in the system log). The pool
stopped, paused itself for 30 minutes and ended; nothing started it again (issue 1066). The record kept only the exit code.
ADR 0070 already handles a stop from the host on Windows (retry once with no retry used, pause when it repeats), but only for
the two Windows exit codes.

## Decision

- An agent that exits with 137 while Autopilot did not end it is a host failure under the rule of ADR 0070. ADR 0070 is not
  changed. The failure text says "killed from outside (SIGKILL, exit code 137)" and that Autopilot did not end it.
- The free tries for it are one, not the policy's count: the task is tried once more without using a retry. A second kill at
  once in the same task, or a kill in another task within the host-failure window (60 s), pauses the pool. The pause or park
  reason starts with "Host failure: an agent was killed from outside (SIGKILL)".
- A kill by Autopilot itself (the role's time limit; a stop or a cleanup, which end the run as cancelled) is not a host
  failure. Its text says "ended by Autopilot" and names the limit (`AgentTimeout.Message`).
- The failure text of a kill from outside carries what the machine looked like: free memory (`MemAvailable` of
  `/proc/meminfo`), the memory pressure (`/proc/pressure/memory`) and the `oom_kill` counter of the cgroup of the pool
  (`memory.events`). A source the system lacks is left out; reading never fails the run (`KillDiagnostics`).
- The pool does not wait for a long time inside the run. When an unattended pool paused itself for a fixed time, whatever the
  reason (host failure, infrastructure, pool master without an answer, usage limit with no scheduled restart), and ended, its stop reason and its report say that nothing will start it again unless a schedule or a person does.

## Consequences

Good: one kill no longer stops the pool; a repeated kill still does, and the record can explain it afterwards.

Bad: a single kill from outside costs a 30 second wait and a rerun of the task's attempt. The memory numbers are read after the
kill, so they are the state a moment later. Non-Linux systems record no numbers.

## Alternatives considered

- Wait inside the pool until the pause ends: holds a slot and a process for a long time, and the person's decision for this
  case is not to.
- Treat every exit 137 as a host failure: a time limit or a stop of Autopilot would then be retried instead of reported.
