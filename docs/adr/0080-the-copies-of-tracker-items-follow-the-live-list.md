# 0080. The copies of tracker items follow the live list

## Status

accepted

## Date

2026-12-07

## Context

A project whose tasks come from a tracker had two sets of the same work items that disagreed.

The list of open items (the Tasks and Pipeline pages, triage, the pool, the Inbox) is read from the tracker and
kept for a short time, so it is always current.

The task panel reads a copy of the item from the workspace: its text, labels and history. A copy was made only
by a manual import. So a new item in the list had no copy and its panel was empty, a changed item showed its old
text, and an item that was closed in the tracker or left the query kept an open copy for ever. Nothing said how
old the copies were except one "last synced" time.

## Decision

The live list is the one source of what is open. The copies are a local mirror of that list, kept by the web UI
itself: every time the list is really read from the tracker (not served from the short keep), each listed item's
copy is created or updated, and every open copy whose item the list no longer holds is closed, with a history
entry that says so. A copy reopens when its item comes back. The time of that read is the "last synced" time.

This needs no timer and no setting. The copies are as fresh as the list a person is looking at. Nothing is
written to the tracker. Closing a copy does not touch the pool, because the pool knows a tracker item by its
tracker id, not by the number of its copy. An item that cannot be stored as a task (no title) gets no copy, and
a failure while storing never loses the list.

The manual import (`autopilot ado import` and the button on the Settings page) stays for a first fill before the
pages are opened and for a dry run; it is no longer needed to keep the copies current.

## Consequences

Good: the list and the panel show the same items, text and state; a new item can be opened as soon as it is
listed; finished items stop looking open in their copy; nobody has to remember to import.

Bad: reading a page now writes to the workspace database when the tracker returned something new (one lookup per
listed item per read, a write only for a change). The copies follow the list only while someone uses the web UI:
the CLI and the pool read the tracker directly and do not need them. A read that returns an empty list by
mistake closes every copy until the next good read reopens them.

## Alternatives considered

Remove the copies and read the item from the tracker when the panel opens: one data set by construction, but
the panel's history, the workspace-side comments and the stored triage notes hang on the copy, the panel would
need the network for every open, and it is a redesign of the task detail.

Refresh the copies on a timer: also keeps them current when nobody looks, but it reads the tracker when nobody
needs it, needs an interval setting, and still leaves a gap between the list on screen and the copies.

Remove the live list and show the copies: the list would be as old as the last import, which is the defect.
