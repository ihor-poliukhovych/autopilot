# 0047. A scheduled run may call the Autopilot CLI of its own project

## Status

accepted

## Date

2026-12-06

## Context

Task 762. It extends D-073 (ADR-less, in `DECISIONS.md`). A scheduled prompt run is one headless agent in the repository
folder. Its shell commands were `git status`, `git diff`, `git log` and the implementer's list, so it could not read or
change anything of Autopilot itself. The `autopilot` on PATH could also be an older global tool without `task
close-merged` or `intake github`. The automations of tasks 763 to 766 (close merged tasks, pool report, stale task
triage, GitHub intake) need the CLI of the build that runs them.

## Decision

- A scheduled run gets the running build's folder first on `PATH`, and `AUTOPILOT` (full path of the program) and
  `AUTOPILOT_WORKSPACE` (the workspace root) in its environment, so `autopilot` is the same build as the UI.
- For scheduled runs only, the allowed commands include exactly these nine, each with `--project <own key>` fixed:
  `autopilot task list`, `task show`, `task comment`, `task close-merged`, `autopilot list`, `autopilot pool status`,
  `autopilot runs`, `autopilot intake github` and `autopilot stats`. Nothing that starts a pool, merges, deletes or
  changes settings (`pool run`, `task close <id>`, `schedule`, settings commands are not on the list).
- The tool policy enforces the project: a command matches a list line only when it has the line's `--project <key>`
  and no other `--project` or `--workspace` (also in the `--project=other` form). A command with no `--project` is
  denied, so it never acts on another project. The shell rules stay: `$`, quotes, chaining and redirection are denied.
- The implementer role is unchanged: neither `roles.implementer.allowedCommands` nor its policy hold an autopilot
  command. The list is added in `ScheduledPromptRunner` only.

## Consequences

Good: automations can read and tidy their own project with the build that runs them, and the reach is a short list
checked in code, not in the prompt.

Bad: `task comment` and `task close-merged` change the project's tasks, and `intake github` reads GitHub with the
project's own settings. A schedule's prompt can therefore change task text of its project; it cannot reach another
project, start work or change settings.

## Alternatives considered

- Allow `autopilot` with any arguments: it reaches `pool run`, merges and settings.
- Only `task list` (the first slice): the four automations need the whole list.
- Pass the project in the prompt and trust the agent: a prompt cannot enforce it; the policy can.
