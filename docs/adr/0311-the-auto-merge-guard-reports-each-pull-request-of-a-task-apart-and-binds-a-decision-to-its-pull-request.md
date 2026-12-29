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
  `auto-merge-not-switched-off`, `auto-merge-not-stored`) is one item per task and kind, not one item per task. A
  dismissal hides it when it is of the same kind and either has the same head or dismissed a signal as new as this one or newer,
  whatever its head. A dismissal of another kind does not hide it, even a newer one. A still-on signal still hides the
  head-moved signal of the task, but not the report of an ended pull request.
- The decision stores the numbers of the pull requests whose switch-off failed (`FailedPullRequests`). The end of the failure
  names only those pull requests, so a pull request merged under its own decision, or one that a person switched off by hand, is
  no longer named for it. For a decision stored before this record, which has no numbers, and when one of the numbered pull
  requests has left the listing, the end names every merged pull request of the task, or, when none is merged and none is open,
  every closed one; it does not read them from the text. The text is read only to tell, while another pull request still has
  auto-merge on, whether a merged one was part of the failure.
- The decision stores the number of the pull request it was made for (`PullRequest`, set by the publisher from the address of
  the result). A stored decision keeps auto-merge on only for that pull request at the judged commit: another pull request of the
  task is switched off even at the same commit. A decision without the number is bound to the commit alone, as before.
- A publish that starts is stored apart from the time of the decision (`PublishStartedAt`), on a stored "on" decision of the
  task. It is no longer written to `DecidedAt`, so a publish that started and one that stored the same decision again can be
  told apart. The 30 minutes of 0306 count from either time. A decision without the field is read as before.
- The guard stores "off" after switching off only over the decision it read: a publish that stored one since then, even an equal
  one, keeps it "on". While a publish that started less than 30 minutes ago has stored nothing, the guard switches off but keeps
  the decision "on", because that publish may still switch auto-merge on and be stopped. A recorded failure of the switch-off
  is cleared then. So the case of a time renewed during a switch-off (issue 1306) stays "on" on purpose, until the first look
  after the 30 minutes.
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
  when a look found it on, not only until a look after 30 minutes. A look that keeps it on (the head is the judged commit of
  that pull request) does not store "off", so the 30 minutes never end that. A look that switches it off stores "off", unless a
  publish is under way as above.

Also, the limit "which pull request the failed switch-off was about is only in the text of the reason" of 0306 no longer holds
for a decision stored by this version.

## Consequences

Good: two reports of one look are both seen and dismissed apart, the end of a failure names the right pull request, a publish
that is stopped half way stays watched, and a lost decision is in the Inbox.

Bad: one task can show up to three auto-merge items (the still-on signal hides the head-moved one). For up to 30 minutes after
a publish that stored nothing, a switched-off decision stays "on". A decision stored by an older version (no numbers) keeps the old, wider
naming. A person who dismisses an auto-merge signal must dismiss each kind.

## Alternatives considered

- Keep one item per task and join the texts of the signals: rejected, a dismissal then hides both, which is the defect.
- Parse the pull request number from the text of the reason: rejected, the text is for people and changes.
- Store the failed pull requests as a list: rejected, the record is compared as a whole (`AutoMergeStore.Replace`) and a list
  compares by reference.
