# 0068. A slow test suite can be left to the merge gate

## Status

accepted

## Date

2026-12-07

## Context

An agent's shell command may run for 10 minutes at most. A longer test run moved to the background, where the agent
could not read its result; the run stayed open after the final answer and the time was lost (task 798: about 90 of
200 minutes). The gate runs the whole suite on every task anyway.

## Decision

The runner starts Claude Code with `CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1`. A project may set
`commands.fullTestsInGateOnly`; its agents are then denied the configured test command and any `dotnet test`
without `--filter`, and their prompt says so.

## Consequences

Good: no agent time goes into test runs that cannot finish, and no run is held open by a background shell.

Bad: with the setting on, a failure outside the agent's own tests is first seen by the gate and costs one more round.
A command that reaches its time limit is now stopped.

## Alternatives considered

A longer Bash time limit: the agent would still repeat the gate's work. Denying the full suite in every project:
a project without a test filter would leave its agents with no tests at all.
