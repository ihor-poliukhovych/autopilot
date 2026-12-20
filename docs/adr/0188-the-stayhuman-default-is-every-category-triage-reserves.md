# 0188. The stayHuman default is every category triage reserves

## Status

superseded by 0214

## Date

2026-12-15

## Context

Issue #608. Triage marks questions about rules, contracts, settings and stored data as needing a person. `pool.master.stayHuman`
defaulted only to secrets and paid, so in Autopilot mode the master answered many questions in those reserved categories.
Triage and the pool master also kept separate lists of the categories.

## Decision

- One list, `PoolCategories.All`, names the six person-only categories: secrets, stored-data, contracts, paid, settings, rules.
  `PoolWaiting.OwnerOnly` is built from it.
- `PoolCategories.DefaultStayHuman` is that whole list, and `pool.master.stayHuman` defaults to it.
- An explicit `stayHuman` list stays exactly as written. A project allows the master to answer a category by writing a list
  without it.
- The Inbox park names the category ("parked: stored-data").

## Consequences

Good: with default settings a stored-data, contracts, settings or rules question stays in the Inbox in Autopilot mode.

Bad: a project that relied on the old default now sees more questions wait for a person until it writes its own list.

## Alternatives considered

- A new key that adds categories to the default: one more public setting, and two ways to say the same thing.
- Treat a saved list as "plus the new categories": quietly changes lists projects already saved.
