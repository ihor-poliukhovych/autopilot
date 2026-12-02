# 0028. A big task runs as vertical slices on one branch, not as new items

## Status

accepted

## Date

2026-11-29

## Context

This record was D-025 in DECISIONS.md. Its text is kept as written there, under Decision.

## Decision

Triage asked to split tasks that were "too big for one agent task", and neither triage nor the pool
master can create items, so the same question came back after every answer. Splitting into new items is
also wrong in general: tasks can come from an outside tracker, where the tool must not add items on its
own, and a chain of small items costs a full triage, review and gate each and runs one after another.

Decision: a big task gets a plan of 2 to 6 vertical slices and runs as one task on one branch. A slice is
a thin end-to-end change through every layer it needs (a tracer bullet first), with its own tests, that
builds and passes before the next slice starts. Layers (all models, then all endpoints, then the UI) are
not slices. One review, one gate and one merge for the whole task; the gate limits take the slice count
into account. Task 565 builds it.

Consequences: no items are created in a tracker, a person is not asked to split, and each slice is
checked by the build and tests. Splitting into items stays for work that is really independent and can
run in parallel slots.

## Consequences

None recorded separately in DECISIONS.md.

## Alternatives considered

None recorded separately in DECISIONS.md.
