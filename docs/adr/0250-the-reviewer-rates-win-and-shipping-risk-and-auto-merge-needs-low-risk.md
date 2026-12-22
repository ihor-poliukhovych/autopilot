# 0250. The reviewer rates win and shipping risk, and auto-merge needs low shipping risk

## Status

accepted

## Date

2026-12-20

## Context

The reviewer gives a verdict and findings, and triage gives a task a risk. When several pull requests wait for a merge
decision, nothing says per change how much it gains and how risky it is to ship as it stands. The severity of the
problem a task fixes and the risk of its patch get mixed, and a green gate or green CI is read as "safe to merge".
ADR 0235 lets auto-merge merge a change that touches no risk path, holds no assertion change and has a clean leak check.

## Decision

- The reviewer rates every change on two separate axes, each with `level` and a one-line `reason`: `win` (high, medium,
  low: how much the people who use the product gain; how often the path runs counts) and `shippingRisk` (low, medium,
  high). Low shipping risk means the exact current diff would be shipped as it is, with no fix, extra test or caveat.
  A green gate, green CI or bot approvals alone do not make it low, and the severity of the problem the task fixes does
  not raise or lower it.
- The ratings are parsed into `ReviewResult` (`Win`, `ShippingRisk`; a missing or unknown level is no rating), written to
  `PULL_REQUEST.md` and the GitHub pull request body, stored per task in `ratings.json` of the project folder, and shown on
  the task page, the Inbox card and the Pool page. The Pool page lists waiting published pull requests with high win first
  and low shipping risk first.
- This adds a condition to ADR 0235: auto-merge is turned on only when the reviewer rated the shipping risk low. Medium,
  high or no rating means no auto-merge, and the stored reason names the rating (for example "not auto-merged: the reviewer
  rates the shipping risk medium"). All other conditions of ADR 0235 stay.

## Consequences

Good: a person sees per change what it gains and what it risks before merging, and auto-merge never merges a change the
reviewer does not call safe to ship as it is.

Bad: the reviewer prompt is longer, and the ratings are the model's judgement. A run without a rating is never auto-merged.

## Alternatives considered

- Reuse triage risk: it rates the task before the code exists and mixes in the severity of the problem.
- One combined score: a severe bug fixed by a safe patch and a speed-up by a risky one would look the same.
