# 0175. The Azure DevOps intake is a built-in automation

## Status

accepted

## Date

2026-12-13

## Context

Issue #577 (task 1055). In a project whose tasks come from Azure DevOps, a work item filed overnight waited until someone ran
`autopilot ado import` and started triage by hand. GitHub issues are already taken in on a schedule by the built-in automation
`github-intake` (ADR 0101), with the pool entry set by `intake.github.autoQueue` (ADR 0116).

## Decision

- A setting `intake.azureDevOps` with `enabled` (default `false`), `intervalMinutes` (5 to 1440, default 30; outside it the
  config check reports it) and `autoQueue` (`off`, `agent-ready`, `master`; absent behaves as `master`, guarded by the
  project-level `autoQueue`, as in ADR 0116).
- With it on, the project has the built-in automation `ado-intake` with its own scheduler job. Turning the setting off removes the
  automation and its job. With it off (the default) neither exists.
- A run imports the project's query through the existing import (`TrackerImportService`, read only), triages every listed item
  that is not triaged or whose text changed (the pool's daily agent-run budget applies), lets the pool master decide agent-ready
  items in Autopilot mode (or queues them for `agent-ready`), and writes a summary. A failed run (a sign-in or import error) fails
  the schedule run, so the Inbox shows its error, and no task is changed because the import is the first step. A run with
  nothing new keeps its short summary on the Automations page (ADR 0112).
- Azure DevOps is only read, apart from what triage already writes with `recordTriage`. The GitHub intake is unchanged.
- Settings, "Tasks and tracker", shows the switch, the interval, auto queue, the last check and "Check now".

## Consequences

Good: a bug filed in Azure DevOps is imported, triaged and, with the master on, in the pool by the morning, as with GitHub.

Bad: the first run of a project with many untriaged items spends the agent-run budget until it is used up; the rest follows on
the next runs. The last check is the last run of the automation, so a project that never ran it shows "Not checked yet".

## Alternatives considered

- Run the import inside the pool loop: ADR 0101 moved the GitHub intake out of it so that it also runs while the pool is stopped.
- Keep the automation row off when the setting is off (as `github-intake` does): the setting is the only switch, so removing
  the row leaves one place to look.
