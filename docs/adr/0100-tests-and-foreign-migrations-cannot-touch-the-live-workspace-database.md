# 0100. Tests and foreign migrations cannot touch the live workspace database

## Status

accepted

## Date

2026-12-08

## Context

A build and test run from a task's work branch resolved the workspace as `--workspace`, then `AUTOPILOT_WORKSPACE`,
then `.autopilot` in the user profile. With neither set, it opened the live `autopilot.db` and applied the branch's
migration 027, while `main` had a different 027. The installed Autopilot then could not open the database, and updating
to `main` did not help: the migrator compared only `MAX(version)`, never the stored name, so `main`'s 027 was skipped.
The old error ("newer than this Autopilot understands. Update Autopilot.") gave wrong advice.

## Decision

- Every test project links `tests/Shared/TestWorkspaceIsolation.cs`. Its module initializer sets `AUTOPILOT_WORKSPACE`
  to a temporary folder when it is not set, so no test, including CLI end-to-end and Doctor tests, reaches the user
  profile. A guard test in `WorkspaceTests` fails if `Workspace.ResolveRoot(null)` returns the profile folder.
- `Workspace.Migrate` reads the applied `schema_version` rows (number and name) before it changes anything. A number
  this build does not have, or a number with another name, raises a `WorkspaceException` that names the migration and
  the database path and says how to back up and recover. Nothing is written.
- We do not refuse to migrate the profile workspace from a "non-release" build (Debug build, git worktree). Such a
  check is easy to get wrong and would block legitimate developer use; the test isolation and the name check cover the incident.

## Consequences

Good: a test run cannot reach the live database, and a database changed by a different build is left as it was, with a
message that says what to do.

Bad: a developer who runs the dev CLI against the live workspace on purpose can still migrate it forward with a
migration that is new, not conflicting. A database whose migration files were renamed later is refused until fixed by hand.

## Alternatives considered

- A hash of each migration script: stronger, but every historical rename would need handling; the name is enough for
  the number clash seen here.
- Reserving migration numbers the way ADR numbers are reserved: needs pool support; a separate change.
- A backup copy before each migration: useful, left for a later change.
