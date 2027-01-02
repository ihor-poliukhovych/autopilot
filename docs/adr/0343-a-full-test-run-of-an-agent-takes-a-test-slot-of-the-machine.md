# 0343. A full test run of an agent takes a test slot of the machine

## Status

accepted

## Date

2027-01-02

## Context

ADR 0262 limits how many test steps of gates run at once on a machine (`gate.maxConcurrentTestSteps`, default 1). It leaves out
the test runs that agents start themselves. With three pools on a computer with 16 cores, two agents of one pool ran
`dotnet test` on the whole solution at the same time, each with 15 build processes, and the load average was between 50 and 69
(other programs ran too). `pool.resources.maxCpuPercent` is read only before an agent starts, and
`commands.fullTestsInGateOnly` is off by default.

Autopilot sees an agent's shell command only through the hooks of Claude Code. By its hooks reference (read on 2027-01-02):

- a PreToolUse hook ends before the command starts, and the command's own timeout starts after it. So a hook can delay a command
  at no cost to it, but it cannot hold anything while the command runs;
- `PostToolUse` runs after a command that worked and `PostToolUseFailure` after one that failed. Neither runs for a command that
  was cancelled. All three carry the same `tool_use_id`;
- a hook that reaches its `timeout` is cancelled, and with `onFailure: "block"` the call is then blocked (ADR 0299).

Shell commands of one agent run one after the other (the agent loop page says so). Agents cannot start a command in the
background: the policy denies it, and the runner switches background tasks off. They have no tool for subagents.

## Decision

- **What is limited.** An allowed Bash call of a task's agent that runs the whole test suite (the configured test command, or a
  `dotnet test` without `--filter`; `ToolPolicyEvaluator.IsWholeTestSuite`) takes one slot of the limit of ADR 0262: the same
  setting, the same slot files, the same queue as the gates. Every other call, also a filtered test run, never waits. There is
  no new setting. This replaces the words "and the agents' own test runs" in the list of what ADR 0262 does not limit; the rest
  of ADR 0262 stays.
- **Who holds the slot.** The process that runs the agent (`AgentTestSlotServer`, part of the runner) takes it with
  `GateTestSlots`. The hook asks through files in the folder `test-slot` of the run folder and waits for the answer.
- **The policy decides first.** The hook asks only after it has decided that the call is allowed. A denied call never asks, and
  no answer, late answer or failure of the wait can change a decision. The slot limits the load of a machine; it is no security rule.
- **When the slot is freed.** When the hook after the command records that it ended; at the agent's next tool call, allowed or
  not, if that hook did not run; when the hook was stopped before it let the command start; and always when the agent process
  ends, is stopped or runs out of its time. When the runner's process dies, the operating system frees it. The runner knows
  whether a hook still waits because the hook holds a file open, the same way the slots work.
- **The hooks after a command** run for Bash only, only record, and have no `onFailure` (ADR 0299).
- **The hook's time limit.** In a run with slots, the `timeout` of the policy hook is its old limit (120 seconds) plus the longest
  wait for a slot, 6 hours. So that a decision that hangs does not hang for hours, the hook itself denies a call whose decision
  takes longer than 120 seconds. `onFailure: "block"` stays, so a hook that fails or times out still blocks the call.
- **The wait costs the agent nothing.** The run's time limit (`roles.<role>.timeoutMinutes`) stands still during the wait. The
  check for slow test runs (ADR 0093) counts from the end of the wait. The wait is stored as waiting time, so it does not count
  against the task's hours (ADR 0052), nor for the self-check's "no new commit" warning (ADR 0054). That check subtracts every
  stored wait of the kind `gate`, so a gate's own waits, for a test slot or for another task's build and test of the same base, are
  left out as well.
- **What a person sees.** The pool slot shows `waits for a test slot` with the minutes, as for a gate. The run log has a line at the
  start and the end of the wait, and `test-slot-log.txt` in the agent's run folder has one line per full test run.
- **When no slot can be had.** The call goes on without a limit: at once when the runner does not answer requests (no `test-slot`
  folder), after 60 seconds without a sign of life from the runner, when the hook cannot record for 60 seconds that it took the
  slot, and after the longest wait. When the slot folder of the
  workspace cannot be used, the limit inside the process holds, as for a gate.

There is no deadlock: an agent holds a slot only while its command runs, its next call frees it before that call asks for one, and
the gate of a task starts only after its agents ended.

## Consequences

Good: full test runs of agents and gates of all pools of a workspace run one after the other by default.

Bad:

- An agent may wait long behind gates and other agents, and its pool slot is taken meanwhile. `commands.fullTestsInGateOnly` avoids
  the run altogether, and a higher limit lets more of them run.
- Every Bash call of an agent starts one more short process, the hook after the command.
- The 120 seconds cover only the decision. A policy hook that hangs outside it (before its own code starts, or while it writes its
  log or its answer) blocks the call, but it may hang until the run's time limit, which goes on then, or for the 6 hours.
- If Claude Code ran two shell commands of one agent at once, the second call would free the slot of the first while it still runs.

Not limited: a `dotnet test` with any `--filter`, also one that leaves out almost nothing, such as `--filter Category!=E2E`, which
loads the machine like a full run; a test command inside another command that `IsWholeTestSuite` does not know, the configured test command with extra
arguments when it is not `dotnet test`, scheduled prompts (their time limit is kept outside the runner) and the runs that
ADR 0262 leaves out.

## Alternatives considered

- The hook holds the slot itself: it ends before the command starts, so it would have to leave a process behind that guesses when
  the command ends.
- The hook rewrites the command to run inside a wrapper that takes the slot: the wait would use up the command's timeout, and the
  command that runs would not be the one the policy checked.
- Deny the call while no slot is free: the agent would use its tool calls and its time to ask again.
- Free the slot only at the next tool call, without a hook after the command: the agent can think for minutes in between.
- A lower CPU priority for agents, or a hint to set `fullTestsInGateOnly`: both help, and neither stops several full runs from
  running at once.
