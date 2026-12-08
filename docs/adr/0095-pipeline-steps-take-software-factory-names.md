# 0095. The pipeline steps take software factory names

## Status

accepted

## Date

2026-12-08

## Context

The owner decided (2 Dec 2026) that the pipeline steps take the names used in software factories, in the UI, the docs
and the code. The names were copied in several places of the web server and the scripts. Stored events, run history and
project config files hold the old names, and run states and checkpoints hold the runner's own ids.

## Decision

The steps a person sees are, in order: Intake, Triage, Spec, Build, Review, Approve, Merge, Verify, Done. One list in
`Autopilot.Core` (`PipelineDisplaySteps`) holds their ids, names and order. Verify has the sub-steps dev and prod. The
web server reads the list; the scripts take it from the cards' dots and from `GET /api/pipeline/steps`.

| Old | New |
|---|---|
| Start | Intake |
| Qualify | Triage |
| (new) | Spec |
| Implement | Build, Review (reviewer rounds, self-review) and Approve (gate, publish) |
| Merge | Merge |
| Verify dev, Verify prod | Verify (dev, prod) |
| Done | Done |

**Alias rule.** An old step name, a runner stage id, an agent run role or a pool slot stage is read as its new step,
ignoring case (`PipelineDisplaySteps.IdOf`). An unknown name gives null. Nothing stored is rewritten or migrated.

**Kept names.** The runner stage ids of `PipelineRegistry`, `RunState`, the `Qualify*Step` classes, the agent run
roles, the role names in config (`roles.implementer` and the others), the `implement` command and the job kinds keep
their names. Only the display layer is renamed.

## Consequences

Good: one place to change a step name; old data and configs keep working.

Bad: the runner's words and the words on screen differ, and the alias map must learn every new role or slot stage.

## Alternatives considered

- Rename the runner ids and run states too: needs a migration of stored run states and checkpoints.
- Keep a list of names in each script: the copies drift apart.
