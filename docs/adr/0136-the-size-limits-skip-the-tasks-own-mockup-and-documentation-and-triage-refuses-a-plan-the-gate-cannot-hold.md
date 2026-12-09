# 0136. The size limits skip the task's own mockup and documentation, and triage refuses a plan the gate cannot hold

## Status

accepted

## Date

2026-12-09

## Context

Issue 404: a UI task with five slices passed build, tests and review, and the merge gate still rejected it with
`933 lines changed outside tests; the limit is 600 (4 slices)`. 310 of those lines were the mockup the pipeline itself
committed in its Spec step (`docs/design/task-<n>-mockup.html`). A second, smaller task failed the same way. The
message did not say which files counted. Triage may plan up to 6 slices, but the gate multiplies its limits by at most
`gate.maxSliceMultiplier` (default 4), so a 5-slice plan was accepted by triage and then could not fit the gate.
ADR 0066 said size limits still see documentation files.

## Decision

1. `scope.files` and `scope.source-lines` do not count the task's own mockup (`TaskScope.IsOwnMockup`) and files that
   match `gate.docPaths`, the same way they do not count `gate.testPaths`. This changes ADR 0066 only in its sentence about
   size limits; the rest of it stands (`paths.*` rules and the ADR and knowledge-base protections still see documentation).
2. The `scope.files` and `scope.source-lines` messages list each counted file with its changed lines, the biggest first
   (ten files at most, then "and N more").
3. Triage code (`OutputParser.TryParseTriage` called from `AutopilotPipeline.TriageOneAsync`) refuses a slice plan with
   more slices than `gate.maxSliceMultiplier` (never more than 6), with the reason, and asks triage once more as it does for
   other refused plans. The gate cap stays as it is. `Prompts/triage.md` is not changed.

## Consequences

Good: a task whose bulk is its mockup or documentation passes; a rejected size limit tells a person what to cut; a plan
the gate could not hold is caught before any agent time is spent.

Bad: a very large documentation change no longer meets a size limit; a project that wants that limits it with
`gate.docPaths`. Triage's prompt still says "2 to 6"; the refusal note it gets on the second ask states the real maximum.

## Alternatives considered

- Multiply the limits by the planned slice count without a cap: rejected, the cap bounds how big one merge can get.
- Tell triage about the cap in `triage.md`: rejected, that file always needs a person; the refusal in code does the job.
