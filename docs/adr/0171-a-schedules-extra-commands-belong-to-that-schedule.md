# 0171. A schedule's extra commands belong to that schedule

## Status

accepted

## Date

2026-12-13

## Context

Issue 576, task 1054. A scheduled run may use `git status`, `git diff`, `git log`, a fixed list of read-only
`autopilot` commands (ADR 0055, ADR 0057) and `roles.implementer.allowedCommands`. A daily error watch needs a command of
its own, such as a log query. The only way to allow it was to add it to the implementer's list, which also hands it to
every build agent of the project.

## Decision

- A prompt schedule has an optional `allowedCommands` list, stored with the schedule in the workspace database (an
  older schedule reads back with an empty list). Its run may use those commands on top of what it has today. Another
  schedule and the implementer role do not get them.
- Only a person sets the list, with `schedule add --allow-command` or the schedule editor on the Automations page.
- The list is checked when saved: a line with a shell operator (the rules of the shell check of a run) is refused, and
  so is any `autopilot` command, because the `autopilot` commands of a scheduled run stay the fixed list (nothing that
  starts a pool, merges, deletes or changes settings). The message names the line.
- `roles.implementer.allowedCommands` and the MCP servers of a schedule are unchanged.

## Consequences

Good: a watch schedule can run its own tool without widening every implementer run; the grant is as narrow as the
schedule that needs it.

Bad: a person can allow any non-operator command to a schedule, so the prompt of that schedule has that reach. The
list is reviewed by the person who writes it, as the role lists are.

## Alternatives considered

- Keep adding such commands to the implementer's list: wider than needed.
- Let the agent of a run extend its own list: the policy would no longer be set by a person.
