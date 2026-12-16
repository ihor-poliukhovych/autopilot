# 0003. Agent runs through Claude Code on a subscription

## Status

superseded by 0195

## Date

Not recorded

## Context

Why: it works with the plan people already have, and Claude Code ships good file and
search tools. Limits are still enforced in code: per-role tool lists on the command
line, isolated settings sources, and a PreToolUse hook that checks every call.

## Decision

The agent runs as Claude Code in headless mode (`claude -p`), signed in with a
Claude subscription. No API key is needed or supported for now.

Superseded in part by 0195: the subscription stays the default and the signed-in `claude -p`
stays the runner unless a project or role opts in to `api`, `bedrock` or `vertex`. The
statement "no API key is supported" no longer holds; the rest of this record still does.

## Consequences

Trade-off: runs use the subscription's usage limits, and turn and token numbers come
from Claude Code's JSON output rather than from our own API client. An API-key runner
can be added later behind the same `IAgentRunner` interface.

## Alternatives considered

An API-key runner. No API key is needed or supported for now; an API-key runner
can be added later behind the same `IAgentRunner` interface.
