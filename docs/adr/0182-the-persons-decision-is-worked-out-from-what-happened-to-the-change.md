# 0182. The person's decision is worked out from what happened to the change

## Status

accepted

## Date

2026-12-15

## Context

The agreement rate between the gate and the person needs the person's decision on each run. `autopilot decide` was
recorded on 7 of about 1,000 runs, so the rate of the busiest project was empty and the trust levels could not use it.
The author and the message of a commit cannot tell a person's commit from the agent's: the agent identity defaults to
the repository's git author (ADR 0155) and agent trailers can be stripped.

## Decision

Autopilot works the decision out from what happened to the change. Each run stores the head the gate judged
(`gated_head`). When the task's branch reaches the base branch, the decision is `merged`; when the branch has any commit
after the stored head (or no longer holds it), the source is `merged-with-changes`, whoever made the commit. A task closed
with a branch that is not in the base branch, a task whose merge is no longer in the integration branch, and a task whose
merge a commit of the integration branch reverts are recorded as `rejected` (sources `closed-unmerged`, `taken-out`,
`reverted`). A gate rejection that a person merged anyway is the existing "gate too strict" count.

Every decision has a `decision_source`. `autopilot decide` and the Merge button record the source `person`, replace a
derived decision, and are never replaced by one. A revert may replace a derived merge. A failed lookup records nothing.
`autopilot stats`, `autopilot runs` and the task page show the decision with its source.

## Consequences

Good: the agreement rate fills without a command, and a person's word still wins.

Bad: a commit after the gated head counts as a person's change even when the pool made it; a squash merge that
deletes the branch before Autopilot looks cannot be told from an unchanged one, so it counts as merged unchanged.

## Alternatives considered

Telling the person's commit by author or trailer: not reliable, see Context. Asking the person after each merge: it is
the command that was almost never used.
