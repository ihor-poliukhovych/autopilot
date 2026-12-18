# 0216. A new worktree is built once before the agent, and a stall never blocks a file write

## Status

accepted

## Date

2026-12-18

## Context

Task 1123 (issue 724): in a new task worktree under the app data folder, `dotnet build` of the solution failed with MSB4025
on different projects every time. The implementer could not tell the broken environment from its own mistake, read for 40
tool calls, and the stall check then denied every further call, the first Edit and Write included. The run ended with "no
changes" and nothing saved.

## Decision

- After `commands.setup` (also on a cache hit) and before any implementer run, the pipeline runs `commands.build` once in
  the new worktree. Nothing extra runs when there is no build command.
- When that build is red and its output has a project-load error (MSB4025, MSB4019, MSB4236, NETSDK1004; the pure function
  `ProjectLoadErrors.Find`), the run stops with a failure that starts with `InfrastructureErrors.SetupFailedMarker`. The
  output is written to `worktree-build.txt` in the run folder. Any other red build (a compile error, for example) and a
  green build go on to the implementer as before.
- `StallTracker.Check` never denies Edit, Write, MultiEdit and NotebookEdit. The call is still counted, so a write that
  changes the worktree resets the quiet count and the next call of any tool is allowed again. Other tools are denied as
  before.

## Consequences

Good: a broken worktree is reported as an infrastructure error with its log, not as an agent that read too much. A stalled
run can always save what it has worked out.

Bad: one extra build per new worktree, which the implementer's own first build would often have paid anyway. Detection is
by error code, so a new kind of load error needs a code added.

## Alternatives considered

- Build in doctor only: it checks the main checkout, which built fine in this case.
- Fail on any red build: a task that starts from a red base or whose first test is red would never reach the implementer.
- Keep denying writes but ask the agent to write first: the deny itself is the bug; a message cannot be acted on when the
  action is blocked.
