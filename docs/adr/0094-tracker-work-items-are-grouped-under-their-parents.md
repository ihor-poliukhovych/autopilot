# 0094. Tracker work items are grouped under their parents

## Status

accepted

## Date

2026-12-08

## Context

In Azure DevOps the work is organised as epic, feature, item. Autopilot imported the title, text, state and link of
each work item (ADR 0080) but not its parent, and the task tree of a tracker project was empty by design, so the
Tasks page was a flat list: no groups, no group progress, no "Run N open" for a group.

## Decision

The tracker stays the only source; the imported copies stay read only. The Azure DevOps source reads the parent of
each work item with the field `System.Parent`, which holds the target of the link type
`System.LinkTypes.Hierarchy-Reverse`. No other link type is read for the tree. After each read of the query the
source also reads the ancestors that the query did not return (up to six levels), through `IWorkItemGroups`. These
are never listed as open work: the workspace imports them as copies marked with the label `tracker-group` (and
`kind:epic` or `kind:feature` when the tracker type says so), so they show as group rows.

Following a list sets the parent of every copy from the tracker (a moved item moves in the tree on the next read) and
keeps the copies of the ancestors open or closed as the tracker says. An item whose parent is not known stays at the
root ("Ungrouped"). The task tree of a tracker project is built from the copies, with the tracker id as the node id.
A group copy that holds no item is left out of the tree. Move, New sub-group, New task in a group and Close group are
not offered for a tracker project; "Run N open" takes the open leaves, by their tracker ids. Nothing is written to the
tracker.

## Consequences

Good: groups, counts, progress bars and a group pool run work for tracker projects with no write access to the tracker.

Bad: one more read of the tracker per refreshed list (one batch per level of the hierarchy). A tracker that keeps the
hierarchy in another link type is not grouped.

## Alternatives considered

- Read the `relations` of every item (`$expand=relations`): the batch endpoint does not allow it together with a list
  of fields, so it needs one call per item.
- Group only by what the query returns: the epic and the feature are usually outside the query, so there would be no groups.
