# 0213. closeOnMerge also comments the pull request on the issue when it opens

## Status

accepted

## Date

2026-12-17

## Context

ADR 0089 and ADR 0110 let `intake.github.closeOnMerge` comment on the GitHub issue of a merged task and close it. Between the
import and the merge the reporter hears nothing, although the pool may have opened a pull request days earlier (issue 730).
The write-back already has a `pull-request` event that the pool fires when a task's pull request is opened, with the same
idempotency and failure rules as `released`.

## Decision

With `intake.github.closeOnMerge: true`, the write-back settings in effect (`WithCloseOnMerge`) also hold a GitHub rule for the
`pull-request` event: the comment `Work started: {pullRequest}.` and nothing else (no tag, state or close). ADR 0089 stays as it is.

- A project's own `sync.writeBack.events.pull-request` rule wins; with `closeOnMerge` off nothing is added.
- The text is fixed and holds only the link: nothing from the issue or the task goes into it.
- It uses the same switch and rules as the released comment: the `gh` CLI of the signed-in person, one comment per task and
  pull request (a second firing posts nothing), and a failure is one line in the task history, never an exception.
- When write-back is off and `closeOnMerge` is on, the two legacy rules (`pull-request`, `released`) are all that is on. A project
  that has its own `released` rule and write-back off still writes nothing, as before.
- The rule's `source: github` filter is now also applied to the events the pool fires, so a task of another tracker gets no comment.

## Consequences

Good: the reporter sees the pull request on the issue as soon as it is opened, and the path issue to pull request to merge needs
no person.

Bad: a project that switched `closeOnMerge` on gets one more comment per task. It can turn it off by setting its own
`pull-request` rule with no comment, or `closeOnMerge` off.

## Alternatives considered

A new switch for the pull request comment: more settings for one sentence, and the owner asked for the same switch.
Rejected.

Posting from the pool code directly through `gh`: a second write path next to the write-back that already has the outbox,
idempotency and history. Rejected.
