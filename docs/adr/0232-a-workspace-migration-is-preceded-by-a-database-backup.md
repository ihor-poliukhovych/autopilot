# 0232. A workspace migration is preceded by a database backup

## Status

accepted

## Date

2026-12-19

## Context

Issue 777, task 1143. A new build applies pending workspace migrations to `autopilot.db` at once. After that the
previous build refuses the database (`WorkspaceTooNewException`), so a rollback after a bad release left a tool that
did not start, and the message asked for a backup nobody had taken.

## Decision

- `Workspace.Open` copies the database before the first migration runs, when the applied version is above 0 and below
  `LatestVersion`. A fresh database and one at `LatestVersion` make no backup. The WAL is checkpointed first
  (`PRAGMA wal_checkpoint(TRUNCATE)`).
- The backup lives next to the database and is named `autopilot.db.v<from>-to-v<to>.bak` (`Workspace.BackupPath`).
- The last 3 backups are kept (`Workspace.BackupsKept`), ordered by the from version; older ones are deleted. A backup
  that cannot be written stops the open with a `WorkspaceException` and nothing is migrated.
- Nothing restores a backup automatically: data the new build wrote after the migration would be lost without the
  person knowing. `WorkspaceTooNewException` names the newest backup whose from version is at or below this build's
  `LatestVersion` and tells the person to stop Autopilot and copy it over `autopilot.db`. The self-update
  `MigrationBlocked` text names the backup taken before that migration. Without a backup both messages keep their text.
- `WorkspaceTests.PreviousReleaseVersion` is the workspace version of the last release. A test builds a database at
  that version while it runs (`Workspace.Migrate(connection, upTo)`), fills it, migrates it through `Open` and reads the
  data. No database file is committed. When a release ships a migration, set the constant to that release's
  `LatestVersion`.

## Consequences

Good: a rollback has a database to start from, and a migration that only works on a fresh database fails the upgrade
test. Bad: each migration copies the whole database once, and up to 3 copies use disk space.

## Alternatives considered

- Restore the backup in the rollback of `autopilot update`: rejected, it would silently drop newer data.
- A committed binary fixture of the old database: rejected, binary files are not committed; the test builds it.
