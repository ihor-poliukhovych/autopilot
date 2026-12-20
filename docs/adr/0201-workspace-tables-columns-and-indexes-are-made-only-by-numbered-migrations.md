# 0201. Workspace tables, columns and indexes are made only by numbered migrations

## Status

accepted

## Date

2026-12-16

## Context

ADR 0100 keeps tests and foreign migrations away from the live workspace database and refuses a build that is older than
the database. The schema itself was spread out: 38 numbered scripts in `src/Autopilot.Core/Workspace/Migrations`, and 28
more tables, 6 indexes and about 24 columns made in code with `CREATE TABLE IF NOT EXISTS` and `ALTER TABLE ... ADD COLUMN`
(`PoolStateStore`, `IntegrationService`, `AgentRunStore`, `MasterReviewStore` and others). That was on purpose: D-030 and
ADR 0074 (parts 2 and 3) kept the schema version unchanged, so an older build that shares the workspace kept opening it.
Four scripts (032, 033, 034, 036) were marked `-- additive`: they ran on every open and were never recorded in
`schema_version`. ADR 0100 now refuses an older build whatever the version says, so the reason for the practice is gone,
and the cost remains: the schema version says little about the schema, and a change to the database is hard to review.

## Decision

This extends ADR 0100; it does not change it. It ends the practice "a store creates its own tables or columns, so the
schema version stays" (D-030, ADR 0074 parts 2 and 3) and the `-- additive` scripts.

- Workspace tables, indexes and columns are made only by numbered migrations: the embedded `.sql` files of
  `Workspace/Migrations`, or a code step registered in `Workspace.CodeSteps` when SQL alone cannot do it. No other file
  under `src` runs `CREATE TABLE`, `CREATE INDEX` or `ALTER TABLE ... ADD COLUMN`. A convention test fails when it finds
  one. The exceptions are the `schema_version` bootstrap in `Workspace.cs` and `KbIndex`, which is the separate,
  rebuildable `kb-index.db`.
- Migration 039 creates every table the stores made, and the four tables of the former additive scripts, with
  `CREATE TABLE IF NOT EXISTS`. Migration 040 (`StoreColumnsMigration`) adds, for a table an older build made, each later
  column it lacks, after looking at `pragma_table_info`, and renames the old step ids once (`StepIdRename`). Migration 041
  creates the indexes. A database that has a table or a column keeps it and its rows.
- The `-- additive` mechanism is removed. Scripts 032, 033, 034 and 036 are ordinary numbered steps; a database already
  at 037 or later gets their tables from 039.
- The migrations run once per process and database. Every open reads the highest version from `schema_version`: a version
  above the one this build knows raises `WorkspaceTooNewException` at once, so a newer build that migrated the database
  while this process runs is noticed. The migration work is skipped only when the version equals the latest and this
  process has already checked that database; any other version runs the full migration, including the name check of ADR 0100.
- `autopilot doctor` prints "workspace schema" with the applied version and the latest this build knows, and fails when
  the database is newer.

## Consequences

Good: the schema version says what the schema is, and a schema change is one new numbered file to review. A convention
test keeps it so. An open of an up-to-date database costs one query.

Bad: a change to a table needs a new migration number, and two parallel tasks can pick the same number (ADR 0053 renumbers
ADRs, not migrations; the "used twice" check of `Workspace` catches it at once). An older build that shares the workspace
is refused after the upgrade, as ADR 0100 already says.

## Alternatives considered

- Keep the table creation in the stores and only move the version: the schema stays in many places.
- Run the migrations on every open as before: about 200 call sites, the pool many times a second, for a schema that
  cannot change under a running build. Reading one number is enough to notice a change.
- Add every column with `ALTER TABLE` and ignore the "duplicate column" error: hides real errors, and SQLite has no
  `ADD COLUMN IF NOT EXISTS`.
