# 0258. A change to a needs-person path is held as a draft for a person, not rejected

## Status

accepted

## Date

2026-12-21

## Context

ADR 0252 made `src/Autopilot.Core/Prompts/*.md`, `*.schema.json` and `PromptLibrary.cs` (with the other built-in
`MergeGate.NeedsPersonPaths`) paths that always need a person. The gate adds a `paths.needs-person` finding, and any finding
gives the outcome `rejected`. A change whose only finding was that one (build and tests passed, the reviewer approved) was
therefore a failed attempt: the agent ran again, the retries were used up and the task parked. Four tasks parked this way
(1166, 1167, 1171, 1172). Triage, the master and the docs said "held for a person"; the gate said "rejected".

## Decision

- The hold is made in the pipeline (`AutopilotPipeline.Steps.cs`, gate step), not in `src/Autopilot.Core/Gate/**`, like the
  hold of ADR 0203. The gate rules and the finding stay as they are.
- Right after the gate decision the pipeline takes `paths.needs-person` out of the findings. Every later step (the fix round
  classification, the retry note, `REJECTED.md`, the master's view) sees only the other findings, so the implementer is never
  asked to fix it.
- When it was the only finding, the decision becomes `passed`: the build and tests passed and the reviewer approved (a
  missing approval, a failed build or a failed test is its own finding and still rejects). The change is published as a
  pull request that waits for a person. No retry is used and the task does not park. The finding stays in the gate report as
  a warning, and in `gate-log.txt`.
- In the pool, a published result that carries the `paths.needs-person` warning (`ImplementResult.NeedsPersonHold`) parks the
  task with `ParkCode.NeedsPersonReview` instead of merging it into the integration branch. The park reason starts with the
  pull request link, the page shows "waiting for your review", no failure or retry is counted and the re-check leaves it.
- With other findings the rules are unchanged: a fix round for those findings only, a rejection when they cannot be fixed.
  After a fix round the change ends as a draft waiting for a person.
- `AutoMergeRules.WhyNot` refuses auto-merge when the gate's list of changed files has a `MergeGate.NeedsPersonPaths` path, whatever the project's
  `riskPaths` say. No such change merges without a person.

## Consequences

- This does not loosen the gate: the change is never merged without a person's review.
- The pull request is opened as the publisher is configured (a draft by default, ADR 0157); auto-merge is the only thing that
  could skip the person, and it refuses.
- Supersedes nothing; it completes ADR 0252 ("the change goes to a person").

## Alternatives considered

- Change the gate so `paths.needs-person` is not a blocking finding: rejected by the owner; `src/Autopilot.Core/Gate/**` stays
  untouched and the finding stays visible in the report.
- Keep the rejection and tell the master it is expected: the task still parks and uses retries, which is the defect.
