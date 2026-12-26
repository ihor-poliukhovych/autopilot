# 0279. An issue without a configured label is imported only by a person's click

## Status

accepted

## Date

2026-12-26

## Context

The GitHub intake imports only the open issues that carry a label in `intake.github.labels` (`bug` and `enhancement` by
default). People who report through the plain GitHub form cannot always set labels, so their issue stayed unseen until
someone looked at GitHub (issue #902: #891 waited a day). The command `intake github --once` named such issues, but the
report of the scheduled `github-intake` run said only "Nothing new: 12 issues read, 12 already imported." Anyone can open
an issue in a public repository, so importing them without a label or a person would loosen the trust rules of
`docs/GITHUB-INTAKE.md`.

## Decision

- The report of the scheduled run names the open issues it skipped for having no configured label, in its first line
  too (`2 open issues skipped: no configured label (#891, #893)`). A run with no such issue reports as before.
- Each new skipped issue is stored once in the workspace table `skipped_issues` (migration 048, ADR 0201) and shows as one
  Inbox card with Import and Ignore. A later run adds no second card for it.
- Import is a person's click. It calls `LocalTaskService.Import` with the same external id (`github:owner/repo#N`), the
  same labels (`from-github`, plus `bug` or `idea`) and the same sanitised text as a normal intake import, so importing
  twice makes no duplicate. The issue text stays untrusted data (`IssueText`).
- Ignore ends the card for good; no later run shows the issue again. A run never imports an issue without a configured
  label by itself, and no pool, gate or protected-path rule changes: the task is an ordinary untrusted Inbox task that
  only a person can send to the pool.

## Consequences

Good: people who cannot set labels are seen on the next run, and nothing enters the task list without a click.

Bad: the table keeps the title and text of each skipped issue until it is ignored or imported; a person has one more card
to decide.

## Alternatives considered

- Import every open issue: any account could then fill the Inbox of a public repository.
- Only name the issues in the report: the report of a quiet run is read rarely, so the issue would still wait.
- Keep the shown and ignored issues in a file or a setting: ADR 0201 makes workspace data a table made by a numbered migration.
