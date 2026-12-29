# 0311. The auto-merge guard reports each pull request of a task apart and binds a decision to its pull request

## Status

accepted

## Date

2026-12-29

## Context

Issue 1306, left over from the review of 1286 (ADR 0306). ADR 0306 is accepted and is not edited; this record amends it. Four
narrow cases remained, all on the safe side or without a wrong merge: two pull requests of one task reported in one look, a
failure that is read from text, a decision that a publish renewed during a switch-off, and a decision that could not be stored.

## Decision

- The Inbox shows the auto-merge signals of a task apart. A signal of the guard (`auto-merge-head-moved`, `auto-merge-still-on`,
  `auto-merge-not-switched-off`, `auto-merge-not-stored`) is one item per task and kind, not one item per task. Only a
  dismissal of its own kind and head hides it; a dismissal of another signal of the task, even a newer one, does not. A still-on
  signal still hides the head-moved signal of the task, but not the report of an ended pull request.
- The decision stores the numbers of the pull requests whose switch-off failed (`FailedPullRequests`). The end of the failure
  names only those pull requests, so a pull request merged under its own decision, or one that a person switched off by hand, is
  no longer named for it. A decision stored before this record has no numbers and is read as before, from the text of its reason.
- The decision stores the number of the pull request it was made for (`PullRequest`, set by the publisher from the address of
  the result). A stored decision keeps auto-merge on only for that pull request at the judged commit: another pull request of the
  task is switched off even at the same commit. A decision without the number is bound to the commit alone, as before.
- When the guard has switched off every pull request with auto-merge on, it stores "off" over the current record when that is the
  same decision as the one it read, compared as `SameDecision` does (the time `DecidedAt` is not part of it). A publish that
  renewed the time between the listing and the switch-off no longer leaves the record "on".
- A decision that cannot be stored after a publish writes the task signal `auto-merge-not-stored` (a warning, with the judged
  commit) as well as the history line of ADR 0306. Writing the signal never fails the publish.

## Amendment of ADR 0306

Two sentences of the list of limits in 0306 are not exact. They are read like this:

- Where 0306 says that, when one pull request was merged and another one is switched off or fails to be in the same look, the
  Inbox shows only the signal of the second: that is true for an open task only. For a closed task the Inbox shows only the
  report of the merged pull request (`auto-merge-not-switched-off`), because the other signals need an open task. With this
  record an open task shows both.
- Where 0306 says that auto-merge a person turns on stays under the decision of the last publish until a look has stored "off",
  for 30 minutes after the publish and longer when no look ran since: the decision applies also for as long as auto-merge stays on
  when a look found it on, not only until a look after 30 minutes. A look that finds it on does not store "off" (it switches it
  off when the head is not the judged commit, or keeps it), so the 30 minutes never end that.

Also, the limit "which pull request the failed switch-off was about is only in the text of the reason" of 0306 no longer holds
for a decision stored by this version.

## Consequences

Good: two reports of one look are both seen and dismissed apart, the end of a failure names the right pull request, a renewed
time cannot keep a switched-off decision "on", and a lost decision is in the Inbox.

Bad: one task can show up to four auto-merge items. A decision stored by an older version (no numbers) keeps the old, wider
naming. A person who dismisses an auto-merge signal must dismiss each kind.

## Alternatives considered

- Keep one item per task and join the texts of the signals: rejected, a dismissal then hides both, which is the defect.
- Parse the pull request number from the text of the reason: rejected, the text is for people and changes.
- Store the failed pull requests as a list: rejected, the record is compared as a whole (`AutoMergeStore.Replace`) and a list
  compares by reference.
