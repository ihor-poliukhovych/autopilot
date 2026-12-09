# 0134. One setting names the tracker's in-progress and done states

## Status

accepted

## Date

2026-12-09

## Context

`sync.writeBack` (ADR 0073, ADR 0110) can set a state per event, but a project has to know which of the twelve events means
"work began" and which means "work is done" and write exact state names for each. Azure DevOps also has the older
`stateMap` of the triage and implement pipeline, which moves an item to "done" when the draft pull request appears,
before anyone reviewed it. Nothing stops a restart from moving an item back to the in-progress state.

## Decision

1. **A new public setting `sync.writeBack.states`** with `started` (alias `inProgress`), `done` and `doneOn`
   (`pull-request`, `merged` or `released`; default `released`). It maps onto the existing `events.<event>.state`: the
   `started` event gets `states.started`, the `doneOn` event gets `states.done`. A `state` written by hand in `events`
   wins for its event. Nothing changes when `states` is not set, and write-back stays off by default.
2. **Forward only.** A write for `started` carries the done state as a state the item must not be moved back from; the
   Azure DevOps connector leaves such an item alone and says why. Items in a finished state were already left alone.
3. **Same machinery.** Preview, outbox, idempotency, retries, history and the rule that a failed write never fails a run are
   those of `sync.writeBack`; this decision adds no new write path.
4. **Identity unchanged.** Writes use the credentials the sync already uses (the `publisher` block, then the tracker
   module's `auth`). No new identity or credential setting.
5. **Azure DevOps only.** GitHub issues ignore `states` (the existing note "tag and state are not written to GitHub issues"
   is the history note); no labels are written.
6. **`stateMap` stays** as it is, and `autopilot doctor` warns when it is set together with `states`.

## Consequences

Good: two names instead of twelve events; a sensible definition of "done" (released) by default; no way back from done
to in-progress; existing settings keep working (forward-only migration).

Bad: `stateMap draft-pr=Resolved` still fires in the pipeline, so the two mechanisms can disagree until the project removes
`stateMap`; doctor only warns. Which state is "past" is known only for the one named in `states.done`, not for an arbitrary
workflow order.

## Alternatives considered

- **Replace `stateMap`.** It would change the behaviour of existing projects; deferred, a later decision can remove it.
- **Order the tracker's states by their category.** Needs new tracker calls and per-type workflows; the single named done
  state covers the acceptance criteria.
- **GitHub labels for states.** Out of scope; the `tag` rule already writes labels where wanted.
