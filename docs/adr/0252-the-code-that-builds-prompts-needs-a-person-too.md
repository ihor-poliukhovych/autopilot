# 0252. The code that builds prompts needs a person too

## Status

accepted

## Date

2026-12-21

## Context

ADR 0091 made `src/Autopilot.Core/Prompts/*.md` a built-in path that always needs a person: the role prompts steer every
later run, so a change nobody reads must not be merged. A task that was held for editing `triage.md` came back with the
same instruction added to the prompt from `PromptLibrary.cs` instead, and its output field added to `triage.schema.json`.
Neither file matched the list, so the change passed the gate and was merged without a person (it was reverted in #841).
`PromptLibrary.cs` writes text into the prompts at run time, and the schema files decide what the roles may answer, so
they steer the runs as much as the `.md` files do.

## Decision

`MergeGate.NeedsPersonPaths` is the list of ADR 0091 plus `src/Autopilot.Core/Prompts/*.schema.json` and
`src/Autopilot.Core/Prompts/PromptLibrary.cs`. Everything else in ADR 0091 holds: agents may still change these files,
and the gate adds a `paths.needs-person` finding with `HighRisk: true` that names them, so the change goes to a person.

## Consequences

Good: prompt text and the shape of a role's answer cannot reach main without a person, whichever file they are written in.

Bad: more changes wait for a person, including small code fixes in `PromptLibrary.cs`. Other code that builds a prompt
outside this folder is still not covered; it is found by review, not by this list.

## Alternatives considered

- All of `src/Autopilot.Core/Prompts/**`: it also holds the output parser and helpers that do not change what a role is
  told; holding every fix there would cost more than it protects.
- A project setting only (`riskPaths`): a project's own agent could edit it, and the built-in list is what holds for
  every project.
