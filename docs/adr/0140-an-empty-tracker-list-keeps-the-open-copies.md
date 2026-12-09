# 0140. An empty tracker list keeps the open copies

## Status

accepted

## Date

2026-12-09

## Context

[ADR 0080](0080-the-copies-of-tracker-items-follow-the-live-list.md) makes the copies of tracker items follow the live
list and accepts as a consequence that "a read that returns an empty list by mistake closes every copy until the next
good read reopens them".

That mistake happens. The query of an Azure DevOps project is usually "assigned to me", and "me" is the sign-in of the
machine's default Azure CLI. A valid sign-in of the wrong identity (an agent identity with nothing assigned) answers
with an empty list and no error, so every open copy was closed and the Tasks page emptied until the next good read
(issue #397).

## Decision

When a read of the tracker returns an empty list while at least one tracker copy is open, `TrackerImportService.Follow`
closes no copy. Every open copy stays open and gets no history entry. The report carries a warning (`Warning`) that the
tracker returned an empty list and the open copies were kept, and the web host writes it to its log.

Every other rule of ADR 0080 stands: the next non-empty read closes the open copies whose item that list no longer
holds, and an empty list with no open copies changes nothing.

This amends only the consequence quoted above. A per-project Azure CLI configuration folder (`AZURE_CONFIG_DIR`) is not
part of this decision; it is a separate task for a person (authentication).

## Consequences

Good: a wrong sign-in no longer empties the Tasks page; the warning in the log names the cause.

Bad: when the query really becomes empty (the last open item is finished or reassigned), its copy stays open until a
later read returns at least one item. The list on the page is still current; only the copy in the workspace lags.

## Alternatives considered

Close the copies as before: the defect of issue #397.

Show a notice on the page: needs a new field through the list service and the page; the log warning is enough for now.
