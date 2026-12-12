# 0155. The agent identity defaults to the repository's git author, shown in setup

## Status

accepted

## Date

2026-12-11

## Context

Issue 487. A project with no `identity` set made its commits as the placeholder `Autopilot <autopilot@localhost>`. They were
pushed that way, and a person had to amend the author before opening a pull request. `identity.name` and `identity.email` exist
and doctor warns about the placeholder, but only after the first commits. The wizard already offers the repository's git author
before the project is created; the automatic setup and `autopilot init` did not.

## Decision

1. The automatic setup of a new project (ADR 0105) has an `identity` item. With no identity set it reads `git config user.name`
   and `user.email` of the repository and sets them, as an `applied` decision whose summary shows the author and says where to
   change it (Settings > Agent > Agent identity). Without both values it sets nothing and reports `needs-person`.
2. A set identity is never replaced (`kept`). The undo of the auto setup puts the identity back as it was.
3. The built-in placeholder is unchanged for a project nobody set up, and doctor keeps its warning about it.
4. Nothing is committed under a person's name without this decision being shown in the setup summary.

## Consequences

A repository's git author is the person running Autopilot, so branches the agent pushes carry that person as the author.
A team that wants a bot account sets it in Settings, as before.

## Alternatives considered

Keep the placeholder and only warn in doctor: rejected, the warning comes after the first commits are pushed. Ask a person for the identity during the automatic setup: rejected, the repository already names its author.
