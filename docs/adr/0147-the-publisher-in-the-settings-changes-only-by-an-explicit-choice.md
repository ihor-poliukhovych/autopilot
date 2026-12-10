# 0147. The publisher in the settings changes only by an explicit choice

## Status

accepted

## Date

2026-12-10

## Context

Saving the Settings form changed values nobody touched (issue 447): `modules.publisher` went from `local` to
`azure-devops` because `ProjectDraft.ApplyTo` copied the task source into the publisher, and `commands.setup` and every
role the form does not show were reset because `ApplyTo` built new `CommandsConfig` and `RolesConfig` objects. The
publisher decides whether code leaves the machine, so it must not move as a side effect.

## Decision

- `ApplyTo` builds `Commands` and `Roles` with `current.X with { ... }`: a field the form does not edit keeps its saved value.
- `ProjectDraft.Publisher` is nullable. Null, or the saved type, keeps `modules.publisher` as saved. Only a different
  value (`local` or `azure-devops`) changes it. The task source never sets it, and the setup wizard sends none, so a
  new project keeps the default `local` publisher.
- Picking `azure-devops` while the task source is not Azure DevOps needs saved Azure DevOps publisher settings; otherwise
  the save is refused with "Connect Azure DevOps first". An unknown value is refused and names the allowed values.
- The Settings page shows a "Where drafts go" card with the radio choice and a warning when drafts would start to leave
  the computer. There is no extra dialog: the choice and Save are the explicit act.

## Consequences

Good: a save changes only what the person changed; nothing is pushed without a choice.

Bad: a new project with an Azure DevOps task source no longer pushes drafts until the publisher is picked in Settings.

## Alternatives considered

- Keep the publisher following the task source: caused the bug and can send code off the machine unasked.
- A confirm dialog on the change: the radio, the banner and the save bar already make it explicit.
