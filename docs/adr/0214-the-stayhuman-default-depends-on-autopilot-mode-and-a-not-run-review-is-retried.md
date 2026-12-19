# 0214. The stayHuman default depends on Autopilot mode, and a not-run review is retried

## Status

accepted

## Date

2026-12-17

## Context

Issue #727. ADR 0188 made every category the default of `pool.master.stayHuman`. With Autopilot mode on, a project
without its own list therefore kept every categorised question (rules, contracts, settings, stored-data) with the person,
and the master answered almost nothing. Also, a master review that stopped on a usage limit stored the outcome `not-run`,
and nothing looked at the question again after the limit reset.

## Decision

- The effective `stayHuman` is `PoolCategories.EffectiveStayHuman(master, autopilotMode)`: the project's own list when it
  has one (`PoolMasterConfig.StayHumanIsSet`), else `secrets` and `paid` in Autopilot mode, else all six categories.
  Every reader goes through `PoolSettingsResolver`, which uses this helper.
- An explicit list stays exactly as written, in both modes.
- `GET /api/autopilot-mode` and the pool settings (`effective.stayHuman`) show the list for the current mode.
- A `not-run` note is not a review. After a usage limit the question is reviewed again once the limit's reset time has
  passed (the time in the note, else the pool's pause); after another failure (runner down) after 30 minutes.
- `autopilot doctor` warns when Autopilot mode is on and the effective list covers more than `secrets` and `paid`.

## Consequences

Good: in Autopilot mode a rules or settings question is answered by the master, while secrets and paid stay with a person,
so no security or money check gets looser. A limit no longer loses a question.

Bad: a project that relied on the all-category default in Autopilot mode now sees more answers by the master until it
writes its own list. A config default can be changed back cheaply.

## Alternatives considered

- Change the default for both modes: outside Autopilot mode the list is not used by the master, and 0188's reservation
  of the categories for triage would be lost.
- Retry `not-run` on a fixed timer only: it would start a review before the limit resets and fail again.
