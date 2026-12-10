# 0145. The configured remote is used everywhere and saved only when it was chosen

## Status

accepted

## Date

2026-12-10

## Context

A project on Azure DevOps had its module on remote `upstream`, but the first settings save wrote `remote: origin` at the top
level, and `MergedTaskCloser` built `origin/<base>` by hand (issue #448). The default `origin` was serialized into every
saved file, so a value nobody chose became the project's choice.

## Decision

The effective remote (`AutopilotConfig.Remote`) is, in order: the top-level `remote` of autopilot.json, the `remote` of the
work item or publisher module, the remote the base branch tracks (`branch.<base>.remote`, read by `ConfigLoader.Load` and
`ProjectSettingsService.Read`), then `origin`. Files that already set `remote` keep working.

Only what a person set is saved: the file's `remote` is `RemoteSetting`, written only when it is not null; the module and
tracked values are never written back. Adding a project detects the remote (the one the base branch tracks, else origin, else
the only remote) and saves it only when it is not `origin`. Base branch detection (`<remote>/HEAD`, `<remote>/<name>`) uses
the detected remote.

`MergedTaskCloser`, `KbUpdateBranch` and the push of the integration branch use the effective remote. Autopilot's own update
paths (`SelfUpdateHost`, `UpdateService`, `PoolSelfUpdater`) keep their fixed `origin`: they update Autopilot's own clone.

## Consequences

Good: a project whose remote is not `origin` works without a setting; a save changes nothing the person did not touch.

Bad: reading the tracked remote opens the repository once per config load; a folder that is not a repository gives `origin`.

## Alternatives considered

Writing the detected remote always: puts a value in every file that nobody chose, the cause of the bug.
