# 0299. A policy hook that fails or times out blocks the tool call

## Status

accepted

## Date

2026-12-28

## Context

The policy hook is a PreToolUse command hook with a `timeout` (`ClaudeRunFiles.BuildSettingsJson`). By the Claude Code hooks
reference, a PreToolUse command hook that times out, cannot start, or ends with an exit code other than 0 or 2 does not
block the tool call: the call goes on through the normal permission flow. Autopilot's own rules then do not apply to a call
whose hook hangs or crashes. The hook field `onFailure: "block"` makes such a failure block the call. It needs Claude Code
2.1.295 or later.

The caps on followed links in `PathWalk` count steps, not time (found in the review of pull request 1007). On a slow network
disk one call could still reach the hook's time limit.

## Decision

- Every generated hook that enforces a rule has `onFailure: "block"`. Today the policy hook is the only generated hook. A
  hook that only records something must not get the field, so its failure never stops a run.
- The lowest Claude Code version that supports `onFailure` is 2.1.295 (`TestedClaudeCode.OnFailureSince`). What a version
  older than 2.1.295 does with the unknown field is **not known**: it was not checked, and Autopilot does not assume that it
  ignores the field. Such a version is also known to let a failed hook through. `autopilot doctor` warns, and the start of an
  agent run writes a warning line to the run log, that a failed or timed-out policy hook does not block the tool call.
- The oldest tested version, `TestedClaudeCode.Oldest` (2.1.332), is already newer than 2.1.295, so no tested version is
  affected. The warning is for an untested old install.
- The time limit is closed in code. Judging the paths of one call stops after `PathWalk.MaxTime` (30 seconds, well under the
  hook timeout of 120 seconds) and denies the call with: "checking the call's paths took too long, so the call was blocked and
  not run; retry it with a path inside the worktree that has no links in it, or with fewer paths (rule: path-time-limit)".
  The agent can retry or choose a path without links. A call that still reaches the hook timeout is blocked by `onFailure`.

## Consequences

Good: a hook that hangs or crashes no longer lets a call past the rules, and the slow-disk case ends with a message the agent
can act on.

Bad: a real hook failure (for example a cold start that exceeds the timeout) now stops a call instead of letting it through,
so the agent sees a blocked call and has to retry. On Claude Code older than 2.1.295 the behaviour stays as before, with a
warning.

## Alternatives considered

- Leave the hook as it was: a failed hook lets calls through, which breaks the safety rule.
- Refuse to run on a version older than 2.1.295: its behaviour with the unknown field is not known, and no supported version is
  that old, so a warning is enough.
- Count only steps, not time: does not close the slow-disk case.
