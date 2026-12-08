# 0093. Agents do not loop on a test suite longer than the shell limit

## Status

accepted

## Date

2026-12-08

## Context

An agent's shell command may run for 10 minutes at most. Where the test suite takes longer, implementers repeated it
until the role's time limit stopped them. Such a run ended with no turns and no output: 11 runs in 6 tasks in 24 hours.
The next run got the same prompt. The gate runs the tests of every task anyway.

## Decision

- A project may set `commands.fullTestsInGateOnly` (off by default). Its implementer, red-test and reviewer runs are
  then denied the configured test command and any `dotnet test` without `--filter`, and the implementer's prompt says
  so. For these runs the filter operator `~` is allowed inside a `--filter` value.
- In every project, after three unfiltered test runs of about 10 minutes (9.5 or more) in one implementer or red-test
  run, the hook denies further ones and names `--filter`. A run's time is measured from its start to the next tool call.
- A run stopped by the role's time limit keeps its last tool calls and the diff stat of the worktree in its error text.
  When its last three shell calls were all the whole suite, its failure kind is `TestLoop`, and later implementer
  prompts of the task ask for filtered tests only.
- A timed-out resumed session is not started again as a new session in the same step.
- The runner starts Claude Code with `CLAUDE_CODE_DISABLE_BACKGROUND_TASKS=1`.

## Consequences

Good: less agent time goes into test runs that cannot finish, and a stopped run says what it did.

Bad: with the setting on, a failure outside the agent's own tests is first seen by the gate and costs one more round.
The measured time includes the model's thinking before its next call. A command that reaches its time limit is stopped
instead of moving to the background.

## Alternatives considered

A longer shell time limit: the agent would still repeat the gate's work. Denying the full suite in every project: a
project without a test filter would leave its agents with no tests. A PostToolUse hook for exact times: a second hook
for a limit that only needs to be about right.
