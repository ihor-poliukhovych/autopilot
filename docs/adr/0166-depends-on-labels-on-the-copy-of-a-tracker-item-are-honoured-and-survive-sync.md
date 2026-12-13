# 0166. depends-on labels on the copy of a tracker item are honoured by the pool and survive sync

## Status

accepted

## Date

2026-12-13

## Context

Issue #585 (task 1060). A `depends-on:N` label was honoured only for local tasks. In a project whose tasks come from Azure DevOps
or GitHub, a person can label the local copy of an item with `autopilot task label` and the pool accepted it, but the pool read
labels from the tracker item, so the dependent task did not wait for its dependency and could start on a base without the work it
needs. A sync would also have replaced the copy's labels with the tracker's.

## Decision

- For a tracker task the pool reads the `depends-on:N` labels of the tracker item and of its local copy (found by external id =
  the id the pool uses). N is the tracker id. Waiting, the status reason `waits for task N (depends-on)`, parking with
  `DependencyParked` and coming back when the root merges work as for local tasks (ADR 0044).
- `LocalTaskService.Import` keeps the `depends-on:` labels of an existing copy that the tracker does not send. Other labels
  still follow the tracker.
- The tracker's own dependency links (Predecessor, "blocked by") are not read, and the link planner (ADR 0096) stays local-only.

## Consequences

Good: a person's dependency on a tracker task is honoured, also with free slots. A local project is unchanged.

Bad: the label exists only in the workspace and is not written to the tracker; removing it needs `autopilot task label --remove`,
since a sync no longer removes it.

## Alternatives considered

- Only document that the label is ignored for tracker tasks: the pool would still accept a label it does not honour.
- Read the tracker's own links: different on each tracker, and not needed for a person's label to work.
