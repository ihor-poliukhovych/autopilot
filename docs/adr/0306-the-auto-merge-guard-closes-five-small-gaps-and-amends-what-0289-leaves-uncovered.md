# 0306. The auto-merge guard closes five small gaps and amends what 0289 leaves uncovered

## Status

accepted

## Date

2026-12-29

## Context

Issue 1286, found in the review of 1267. ADR 0289 is accepted and is not edited; this record amends its section "What is
still not covered".

## Decision

- The guard drops decisions of closed or missing tasks before it lists pull requests, and does not list when no open task is left.
- When an open task has an open pull request and none has auto-merge on, the stored "on" decision is replaced by "off",
  also without a failed switch-off. A later look then leaves auto-merge that a person turned on alone.
- `AutoMergeStore.Set` and `Replace` take a file lock (`auto-merge.json.lock` in the project folder) across processes around
  the read-modify-write, and each writer uses its own temporary file name. No database migration.
- When `gh pr merge --auto` times out, GitHub may have accepted it. The decision is stored "on" with the judged commit, so the
  guard still checks that pull request; it stores "off" at the next look if no pull request has auto-merge on.
- When a switch-off failed and the pull request is then merged or closed with no auto-merge left, the guard writes the signal
  `auto-merge-head-moved` and a comment that says a commit may have been merged without a decision. It shows in the Inbox.

## Amendment of ADR 0289, "What is still not covered"

- Gone from the list: the repeated listing for closed tasks (it never was a gap in judging, only a cost) and the silent end of a
  failed switch-off.
- Still open, and new: a pull request that GitHub merged between a failed switch-off and the next look is reported only after the
  fact, and a closed pull request is reported although nothing was merged.
- Still open: a timed-out switch-on that GitHub did not accept is stored "on" until the next look stores it "off".
- Still open, unchanged: the other items of the list of ADR 0289.

## Alternatives considered

- Keep the decisions in the workspace database: rejected, it needs a migration and the file is already read by the intake.
- Edit ADR 0289 directly: rejected, an accepted record is not edited.

## Consequences

- A look lists pull requests only when an open task has an "on" decision.
- A writer waits up to 30 seconds for the lock file of another process, then fails.
