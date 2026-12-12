# 0156. Triage puts a detailed description into its comment, never into the item's Description

## Status

accepted

## Date

2026-12-12

## Context

A badly described tracker item (a title, one line) leaves both the people who read it and the agent with a poor text. Triage
reads the code anyway, so it can say clearly what is asked. The question is where that text goes.

## Decision

1. Triage judges the item's text apart from its verdict (`descriptionQuality` `ok` or `poor` with a one-line reason, biased to
   `ok`). Only for a `poor` one it writes `detailedDescription`: what is asked, what the code shows, the expected behaviour and
   open points.
2. On the tracker it is a section "Detailed description (by Autopilot triage)" of the triage comment: of the built-in `triaged`
   comment (ADR 0137), and of the old fixed Azure DevOps comment of a project without `sync.writeBack`. It is never written into
   the work item's Description. A rule with its own `comment` gets it only through `{detailedDescription}`.
3. It is stored with the triage result, given to the build and review prompts marked as triage's reading and not the person's
   words, and shown in the Triage notes of the task page. So it also works with `recordTriage: "local"` and for local tasks.
4. The section heading names Autopilot, also when `signature` is `none`. This is an exception to point 4 of ADR 0137: a reader
   must be able to tell this text from the person's own.

## Consequences

Good: the person's text stays theirs; a comment is append-only, dated and cannot race with an edit of an HTML field; no new write
permission and no new setting. The comment is recognised as Autopilot's own, so it is not read back and does not make triage stale.

Bad: a reader has to scroll to the comments to find it. A change of the triage prompt marks older verdicts as made under older
rules.

## Alternatives considered

Write it into Description: edits a field people own, races with their edits (a read-modify-write on an HTML field), and is hard to
tell apart and undo. It can be a later opt-in setting if people ask for it.
