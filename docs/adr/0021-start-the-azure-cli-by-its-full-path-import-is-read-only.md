# 0021. Start the Azure CLI by its full path; import is read only

## Status

accepted

## Date

2026-11-26

## Context

This record was D-018 in DECISIONS.md. Its text is kept as written there, under Decision.

## Decision

On Windows `az.cmd` started by its bare name from another process prints "Failed to load python
executable." and exits 1, because the batch file cannot find its own folder. The token provider
resolves `az.cmd` or `az.exe` from `PATH`, starts it by full path and removes `PYTHONHOME` and
`PYTHONPATH` for the child. `autopilot ado import` reads the configured query and writes only local
tasks (matched by work item number, so it is idempotent); it never writes to Azure DevOps. The import is a
core service (`TrackerImportService`) that the command line and the web UI both call; the UI offers a
preview (dry run) first and a confirmed import in the project settings.

## Consequences

None recorded separately in DECISIONS.md.

## Alternatives considered

None recorded separately in DECISIONS.md.
