# 0087. A project key can be renamed and the old key stays as an alias

## Status

accepted

## Date

2026-12-06

## Context

ADR 0022 renamed the product to Autopilot, but the project key of this repository in the workspace is still
`dev-autopilot`. The key names the folder `projects/<key>`, every row keyed by the project in `autopilot.db`, the UI
addresses `#/p/<key>/...` and the `--project <key>` calls in saved automations. A key could not be changed.

## Decision

`autopilot project rename <old> <new> [--yes]` (`ProjectRename` in `src/Autopilot.Core/Workspace`) renames a key. Without
`--yes` it prints the folder move and the row count per table and changes nothing. With `--yes` it updates the `projects`
row, every table with a `project_key` column (found in `sqlite_master`, so later tables are covered) and the settings
named after the key, in one transaction that commits after the folder moved; a failure undoes both. It is refused while
a project run lock, a pool heartbeat, a task lock or a triage lock of a live process exists, for an invalid key, a key
that is a project or an alias, an existing folder and an unknown old key.

The old key is stored in the table `project_aliases` (`alias`, `key`, `created_at`), created on first use with
`CREATE TABLE IF NOT EXISTS` and no numbered migration, so a running pool of an older build keeps working. A project key
always wins over an alias, and a new project cannot take an alias. `ProjectRegistry.Resolve` returns the project and the
alias used. `--project <old>` prints a note with the new key; the web server rewrites `/api/projects/<old>/...` to the new
key before routing; the UI redirects `#/p/<old>/...` to `#/p/<new>/...`.

## Consequences

Good: old links, saved automations and scripts keep working after the rename, and a person sees the new key.

Bad: the aliases stay for good (there is no command to remove one), and the web server reads the alias table on each
request whose project key is not a project. Operating system schedule jobs and automation texts that name the old key are
not rewritten; they work through the alias.

## Alternatives considered

- Make `ProjectRegistry.Get` follow aliases: callers that use the key they passed for queries would silently work on the
  wrong key.
- Add a numbered migration for the alias table: an older running pool refuses a newer database version.
- Rename the repository folder too: it belongs to the repository, not to the workspace.
