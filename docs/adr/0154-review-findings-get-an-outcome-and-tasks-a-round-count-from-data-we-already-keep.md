# 0154. Review findings get an outcome and tasks a round count, from data we already keep

## Status

accepted

## Date

2026-12-11

## Context

Task 1005. To improve the reviewer by measurement (change one thing, keep it only if the numbers improve) we need to know
what became of each finding: fixed, wrong, dismissed or still open, and how many review-fix rounds a task needed.
`review-rounds.json` in the run folder already holds every round's verdict and blocking findings with stable ids
(`R{round}-F{n}`), and the status the next reviewer gave each open finding (`fixed`, `withdrawn`, `still-open`). The
reviewer's non-blocking notes and the findings code drops (ADR 0029, ADR 0041) were not kept per round.

## Decision

1. Outcomes are derived, never labelled by a person. A blocking finding is **fixed** when a later round marks it fixed, or
   when the review ended with approve and no round gave it any status; **rejected as wrong** when the reviewer withdrew it;
   **still open** otherwise. Non-blocking notes and dropped findings are **dismissed as not important**; they are counted
   per round (`Dismissed` in the round record), not given ids.
2. When the pool ends a task's pass (done, needs-human or failed), the task event publisher also writes one
   `review-outcomes` event (ADR 0013/0110 log, same idempotency rules): rounds, passed or stopped, each finding with its round
   and outcome, and the dismissed count. It is not a lifecycle event, so no automation kind is built on it.
3. `autopilot stats` (and `--json`) adds the review block for the last `--days` days (default 30): share fixed, share
   rejected as wrong, still open, dismissed, and the distribution of rounds per task. A task counts once, by its latest event.

## Consequences

Good: the numbers come from what runs already write; old run folders read as before (the new field defaults to 0); a
reviewer prompt change can be compared by period.

Bad: "rejected as wrong" is the reviewer's own withdrawal, not a person's or the implementer's verdict; an implementer that
disputes a finding which the reviewer keeps shows as still open. A finding fixed in a final round that gave no status is
assumed fixed because the verdict is approve.

## Alternatives considered

- Ask a person to label findings: rejected, the task forbids it and it would not scale.
- Record an event per finding: rejected, one event per task keeps the log small and the stats a single fold.
