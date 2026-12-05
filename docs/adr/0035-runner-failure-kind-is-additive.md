# 0035. Runner failure kind is additive; the error text stays

## Status

proposed

## Date

2026-12-03

## Context

Task 669. The pool and the pipeline decide on usage limits and infrastructure errors by matching Claude-specific text in
`AgentRunResult.Error`. A second runner would need its own text. Stored run records and `ParkEvidenceCollector` read that
text, so removing it would break readers of stored data.

## Decision

`AgentRunResult` gets an optional `FailureKind? Kind = null` at the end (UsageLimit, Auth, Timeout, Protocol, Policy,
Other); `Error` stays as it is. `IAgentRunner` gets a small capability record with a default value, holding only what
the pool and pipeline need today: structured output, cost reporting and usage-limit signalling. Only the usage-limit/park
check and the infrastructure-error check move to the kind; when the kind is null they fall back to the current text
checks. Stored run records and `ParkEvidenceCollector` are unchanged.

## Consequences

Good: existing callers, stored records and text checks keep working; the change is easy to remove.

Bad: two sources of truth until every runner sets the kind; a runner that leaves it null still depends on Claude's
wording. The pool master's own `FailureKind` (Infrastructure, Task, AutopilotDefect) is a different thing with a similar
name.

## Alternatives considered

- Replace `Error` with the kind: rejected, it breaks readers of stored data.
- A full capability record for every possible runner feature: rejected, only today's needs are modelled.
