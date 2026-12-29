# 0306. The auto-merge guard closes five small gaps and amends what 0289 leaves uncovered

## Status

accepted

## Date

2026-12-29

## Context

Issue 1286, found in the review of 1267. ADR 0289 is accepted and is not edited; this record amends it. The publisher switches
auto-merge off, pushes, switches it on and stores the decision only then. So "no auto-merge on the pull request" at one look
does not prove that the decision "on" is out of date.

## Decision

- The guard looks at open tasks, and at a closed task only while its switch-off is recorded as failed. Other decisions of closed
  or missing tasks cause no listing.
- When a task has an open pull request and none has auto-merge on, the stored "on" decision is replaced by "off", also without a
  failed switch-off, so a later look leaves auto-merge that a person turned on alone. This waits until 30 minutes after the time
  of the decision. A decision stored before this record has no time and is replaced at once.
- The decision carries that time (`DecidedAt`). A publish sets it when it stores the decision, and also before it starts, on a
  stored "on" decision of the task. So a publish of the same commit is never an equal record, and a publish that runs, or dies
  before it stores, leaves the decision watched. The time alone does not make the guard skip a switch-off.
- When `gh pr merge --auto` times out, GitHub may still accept it. The decision is stored "on" with the judged commit and marked
  unconfirmed, the task history says "Auto-merge may be on.", and the 30 minutes above apply.
- When a switch-off failed and pull requests of the task have ended with no open one having auto-merge on, the guard writes the
  signal `auto-merge-not-switched-off` and a comment. It names every merged pull request of the task, and only when none is merged
  and none is open, the closed ones. A merged pull request that the failure names is also reported while another one still has
  auto-merge on.
- A closed task with a failed switch-off whose pull request is no longer in the listing is ended 24 hours after it was closed,
  with the same signal.
- The Inbox shows `auto-merge-not-switched-off` also for a closed task. The other signals need an open task.
- `AutoMergeStore.Set` and `Replace` take a file lock (`auto-merge.json.lock` in the project folder) around the
  read-modify-write, shared by all processes, and each writer uses its own temporary file name. A writer waits 5 seconds for it
  and then fails. No database migration.
- A decision that cannot be stored after a publish does not fail the publish. The task history says it, with the pull request.

## Amendment of ADR 0289

The section "What is still not covered" of 0289 stays true, with two exceptions: a closed task is now looked at while its
switch-off is recorded as failed, and the pool's own update of a published branch switches auto-merge off before it pushes
(ADR 0301). These limits are added:

- A pull request that GitHub merged between a failed switch-off and the next look is reported only after the fact.
- Which pull request the failed switch-off was about is only in the text of the reason. When no open pull request has auto-merge
  on, every merged one of the task is named, so one that was merged earlier under its own decision is named too, also while
  another one is open.
- When one pull request was merged and another one of the task is switched off, or fails to be, in the same look, the Inbox shows
  only the signal of the second. The report of the merged one is then in the comments of the task.
- A timed-out switch-on that GitHub accepts more than 30 minutes later, with no look that saw it before, is not watched.
- A publish that dies after it switched auto-merge on, for a task with no stored "on" decision, is not watched. The same holds
  for a decision that could not be stored.
- Auto-merge that a person turns on is still under the decision of the last publish until a look has stored "off": for 30 minutes
  after the publish, and longer when no look ran since. The guard may switch it off when the head is not the judged commit.

## Consequences

Good: closed tasks no longer cause a listing for ever, a decision that is out of date no longer switches off what a person turned
on, two processes lose no decision, and the end of a failed switch-off is said.

Bad: for up to 30 minutes after a publish a decision stays "on" although no pull request has auto-merge on, and the looks go on.
A closed pull request is reported although nothing was merged. A writer that cannot get the lock file in 5 seconds loses its
decision.

## Alternatives considered

- Replace "on" by "off" only after two looks in a row saw no auto-merge: rejected, two looks can both fall into slow publishes, a
  publish that dies between them still needs a time, and the state of the first look has to be stored as well.
- Keep the decisions in the workspace database: rejected, it needs a migration and the file is already read by the intake.
- Edit ADR 0289 directly: rejected, an accepted record is not edited.
