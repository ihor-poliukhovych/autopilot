# 0126. The publisher of a run is chosen independently of the work item source

## Status

accepted

## Date

2026-12-08

## Context

`implement` took one switch, `--source local`, for two different things: where the work item is read from, and where the
draft goes. With a tracker publisher configured, the only way to keep a draft on the machine was to read the task from
the local files too, so a tracker task had to be copied into a local task first. Worse, `implement <id> --source local
--detach` started the background job without `--source`, so the job ran with the configured modules and could publish a
pull request although the person had asked for a local draft (issue 325).

## Decision

- `implement` has a second option, `--no-publish`: the draft is kept as a local bundle whatever `modules.publisher` says.
  The work item is still read from where the settings or `--source` say.
- `--source local` keeps its meaning (local tasks and a local draft), because a local task id must never be linked to an
  unrelated remote work item.
- `ProjectServices.SelectModules` is the one place that picks the work item source and the publisher. With
  `--no-publish` the publisher setting is replaced by the local one before the modules are built, so a missing tracker
  publisher token cannot stop a run that publishes nothing.
- `--detach` passes `--source` and `--no-publish` to the background job. The web start of a task accepts the same choice
  (`noPublish` in the body of `POST /tasks/{id}/start`).
- Before an implement run, one line says where the draft goes: local, or the name of the publisher.

## Consequences

Good: a tracker task can be tried without anything leaving the machine, and the project settings stay unchanged. A
detached run behaves like the foreground run it replaces.

Bad: two options now touch the same area; the pool, the unattended commands and the web start without the option still
publish as configured.

## Alternatives considered

- Remove the publisher from the settings for one run: changes the project for every other run and is easy to forget.
- Make `--source local` stop meaning "local drafts": would let a local task id reach a tracker publisher.
- A project-wide `publish: false` setting: not per run, and the same problem as editing the settings.
