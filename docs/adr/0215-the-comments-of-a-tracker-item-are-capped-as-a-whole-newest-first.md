# 0215. The comments of a tracker item are capped as a whole, newest first

## Status

accepted

## Date

2026-12-18

## Context

[ADR 0123](0123-tracker-comments-are-untrusted-prompt-data.md) cut each comment of a tracker item at 2,000 characters. A
design brief given as the answer to a triage question was longer. Its last section, the limits (which folders may
change, no new packages), was cut, and triage still returned agent-ready and guessed the missing part. Nothing was
printed. A long brief is a normal way to answer triage, and limits and exceptions tend to come last.

## Decision

This record replaces the per-comment cap of ADR 0123. The rest of ADR 0123 (comments are untrusted data, quoted with
`IssueText.Body`, Autopilot's own comments left out, at most the newest 20) stays.

- The comments section as a whole is capped at 12,000 characters (`AzureDevOpsWorkItemSource.MaxCommentsLength`).
- Comments are kept whole from the newest to the oldest until the cap is used. The section is still written oldest first.
- No single comment is longer than `IssueText.Body`'s 8,000 characters. A comment that does not fit is cut, and one that
  has almost no room left is left out with a heading and a cut note. A cut comment always carries "(The comment was cut
  here.)".
- A cut comment is recorded on `WorkItem.CutComments` with its author, date and the number of characters left out.
  `triage` and `implement` print a warning for each.
- When the cut comment is one of the newest (the newest comment, or one newer than a comment that was kept whole), triage
  returns needs-human whatever the agent answered, with the reason "this comment was cut, split it or shorten it". A cut
  of only an older comment leaves the agent's verdict as it is.

The number 12,000 is a contract of the code, not a security check: comments stay untrusted data. It can be changed by a
later record.

## Consequences

Good: a 5,000-character brief reaches triage whole, the prompt stays bounded, and a cut is never silent.

Bad: a very long discussion still loses its oldest comments, and a person must split a comment longer than 8,000
characters.

## Alternatives considered

- Raise the per-comment cap: still cuts silently and the prompt grows by 20 times the cap.
- Warn only: the run would still start on a text with the limits missing.
