# 0027. A task is not triaged while its dependency is still open

## Status

accepted

## Date

2026-11-29

## Context

This record was D-024 in DECISIONS.md. Its text is kept as written there, under Decision.

## Decision

About 50 of 77 Inbox questions on 29.11 asked whether to wait for a dependency that had not merged
("there is no Pipeline/Full folder"). The pool triaged queued tasks ahead of time, also the ones behind a
depends-on.

Decision: background triage skips a task while one of its dependencies is in the pool, and the Inbox hides
the question of a task whose dependency is still open. The task is triaged again when its dependency is
done (the stored verdict goes stale when the integration branch moves).

Consequences: fewer agent runs and an Inbox with only real questions. A question that is about something
else than the dependency waits until the dependency is done.

## Consequences

None recorded separately in DECISIONS.md.

## Alternatives considered

None recorded separately in DECISIONS.md.
