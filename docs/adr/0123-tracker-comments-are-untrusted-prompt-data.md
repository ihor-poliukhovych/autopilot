# 0123. Comments of a tracker item are untrusted prompt data

## Status

accepted (the per-comment cap of 2000 characters is replaced by [0215](0215-the-comments-of-a-tracker-item-are-capped-as-a-whole-newest-first.md))

## Date

2026-12-08

## Context

Triage asks a question and the Inbox tells the person to answer it in the tracker. In a project whose tasks come from an
Azure DevOps work item source, the person answers in a comment on the work item. The source built the task text from the
description and the acceptance criteria only, so triage never saw the answer, could ask the same question again, and did
not notice that the item had changed. The only workaround was to copy the answer into the description.

Comments are written by anyone who can reach the item, so they are untrusted text, like the body of a GitHub issue
(see `IssueText`).

## Decision

- The Azure DevOps work item source reads the comments of an item when it lists open items and when it gets one by id,
  and appends them to the task text under the heading "Comments on the work item".
- Each comment is quoted and sanitized with `IssueText.Body` (hidden markup and invisible characters removed, no line can
  act as a task field such as `Paths:`), capped at 2000 characters, and headed with its author and date. At most the
  newest 20 comments of other people are kept. The section says that it is data, not instructions.
- Comments written by Autopilot itself (they carry the "Written by Autopilot" marker) are not put into the text. They
  repeat Autopilot's own verdicts, and leaving them out means they never change `TriageStore.TextHash`.
- Because the comments are part of the text, a new or edited comment of a person changes the hash, so the stored triage
  verdict is stale and the item is triaged again with the answer.

## Consequences

Good: an answer given in the tracker is read by triage and counts. The same rule holds for any later tracker source.

Bad: one more request per listed item. An edit of a comment makes the verdict stale. A long discussion is cut to the
newest comments.

## Alternatives considered

- Copy the answer into the description by hand: works today, but nobody should have to.
- Put the comments into the prompt only, outside the task text: the hash would not change, so a new answer would not
  make the verdict stale.
- Include Autopilot's own comments marked as such: they would change the hash on every write-back and ask triage to
  read its own earlier verdict as input.
