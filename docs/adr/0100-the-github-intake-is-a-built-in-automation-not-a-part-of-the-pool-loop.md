# 0100. The GitHub intake is a built-in automation, not a part of the pool loop

## Status

accepted

## Date

2026-12-08

## Context

The GitHub issue intake (task 625) ran only inside the pool loop, every `intake.github.intervalMinutes` while a pool run
was going, and only created tasks. With the pool stopped nothing was imported, and nothing triaged what was imported, so
imported issues piled up as "not triaged". Automations (task 585) already run on the operating system's scheduler
whether or not the pool runs, but all of them were agent prompts.

## Decision

The intake is the built-in automation `github-intake` (kind `github-intake`), one per project, shown on the Automations
page with its last run and cost like the others. It runs Autopilot's own code instead of an agent prompt, started by
`schedule run github-intake` from the operating system's scheduler every `intake.github.intervalMinutes`.

- It exists while `intake.github.enabled` is true. Saving the setting creates or updates it; switching it off, in Settings or
  on the Automations page, removes its job and sets the other side to match.
- One run: import the open issues with the configured labels (same dedupe by external id); triage the new tasks and the
  earlier `from-github` tasks that are not triaged or whose text changed; in Autopilot mode with the pool master on, let the
  master decide for each agent-ready task whether it goes into the pool (decision kind `intake-entry`, once per task, with Undo,
  under the same decision limit and safety rules as other master decisions). With Autopilot mode off nothing joins the pool.
- Triage and master runs count against the pool's daily agent-run budget; a run that finds the budget used up stops
  triaging and leaves the rest for the next run.
- One Inbox report per run that found something (an item of the schedule, replaced by the next run with news); a run that
  found nothing new leaves none.
- The pool loop no longer calls the intake. "Check now" in Settings starts the same automation once.
- The schedule table gains two columns by its own `ALTER TABLE` (`kind`, `every_minutes`), like the earlier added columns,
  so the workspace schema version does not change.

## Consequences

Good: issues are imported and analysed without a pool run; one code path; the master's pool entry is visible and undoable.

Bad: a Windows Task Scheduler job (or crontab line) every N minutes; the triage of a new task is not shown as a job in the
Jobs list but as a step of the automation run. The old agent template "GitHub intake" (a prompt that runs `intake github`) is
now redundant for projects that use the built-in one.

## Alternatives considered

Keep the check in the pool loop and add triage there: still nothing happens with the pool stopped. A prompt automation that
runs the CLI commands: an agent run per interval costs money and cannot decide pool entry under the master's rules.
