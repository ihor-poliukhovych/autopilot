# 0014. Second-opinion reviewer on a different model

## Status

accepted

## Date

2026-12-02

## Context

The implementer's self-review and the reviewer that follows it are both Claude models set per role (ADR 0007).
When they share a model they share blind spots, so a review can miss what the implementer missed. A second read
on a different model is cheap insurance for risky tasks, but nothing yet shows how often it is right, and a paid
agent run on every task is waste. The reviewer must also never become a gate before it has been measured against
what people decide.

## Decision

Add an optional second-opinion step inside the Review step, after the reviewer has answered:

- It is off by default (`secondOpinion.enabled` is false). When on, it runs only when the task's triage risk is at
  least `secondOpinion.minRisk` (default `high`).
- It runs on the model in `secondOpinion.model`, which is required when it is on and must differ from the
  reviewer's model and from the project model.
- It is read-only: tools are Read, Grep and Glob only, no shell, no writable paths.
- It is advice only. Its output is at most 5 findings, each with a file and a line; a finding without a cited
  line is dropped. It goes to `second-opinion.json` in the run folder and to the section "Second opinion (advice
  only)" of `PULL_REQUEST.md`, which the run page shows. The verdict, the gate and the fix rounds never read it.
- A failed or unparsable second opinion is logged and skipped. It never fails or delays the run beyond its own call.

## Consequences

Good: an independent read on the riskiest changes, at a cost a project chooses; no new way to block a merge.

Bad: one more paid agent run for tasks above the threshold; a run resumed after the review had finished does not
run it; the opinion is not shown when the gate rejects the change (the rejection text does not carry it).

## Alternatives considered

- Let the second opinion block the gate or request changes: rejected until its findings are measured against human
  decisions.
- Run it on every task: rejected, too costly for the value on low-risk changes.
- A separate pipeline step with its own entry in the step registry: rejected, it would change every pipeline
  definition and the stage lists for a step that is off by default.
