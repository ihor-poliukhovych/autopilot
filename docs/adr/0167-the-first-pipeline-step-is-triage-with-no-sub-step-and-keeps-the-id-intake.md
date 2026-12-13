# 0167. The first pipeline step is Triage, with no sub-step, and keeps the id intake

## Status

accepted

## Date

2026-12-13

## Context

[ADR 0158](0158-the-pipeline-has-five-steps-with-a-who-badge-per-sub-step.md) named the first step Intake and gave it
one sub-step, Triage. Elsewhere in Autopilot "intake" means taking tasks in from a tracker: the GitHub intake, the
`intake.*` settings and the `autopilot intake` command. A pipeline step with the same name read as that import, and a
step with one sub-step added a level that said nothing.

## Decision

This amends ADR 0158.

- The first step is shown as **Triage**: in the stepper, the task list's step dots, the next-step bar, the filters and
  the docs. It has no sub-step.
- The step carries the who badge itself: the family of the model the latest triage run stored (OPUS, SONNET), and no
  badge when nothing is stored. The steps API gives the stage `by` and `model` for it, as it does for a sub-step.
- The step id stays `intake` everywhere it is stored or addressed: saved filters, addresses, the steps API and stored
  data keep working. The names "Intake", "Start", "Qualify" and "Triage" all read as this step
  (`PipelineDisplaySteps.IdOf`).
- "GitHub intake", `intake.github` and `autopilot intake` keep their meaning and are not renamed.

## Consequences

Good: the pipeline no longer shares a word with the tracker import, and the first step is one level shorter.

Bad: a saved filter or a link that says "Intake" is read through the alias, not by name, so the page shows it as
Triage. The id `intake` no longer matches the name, as `approve` already does not match "Gate".

## Alternatives considered

- Keep "Intake" and only drop the sub-step: the clash with the tracker import stays.
- A new id `triage`: every stored filter, address and API client would need the old id as well, for no change a person
  sees.
