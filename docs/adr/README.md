# Architecture decision records

This folder holds the architecture decision records (ADRs) of Autopilot. An ADR records one
decision: why we made it, what we chose, and what it costs.

## Format

- Each ADR is one file named `NNNN-short-title.md`, where `NNNN` is a four-digit number
  (for example `0001-local-task-store.md`).
- Numbers are unique and never reused. A new ADR takes the next free number. When a pool task's record meets
  another record with the same number in a merge, the pool gives the task's record the next free number itself
  (ADR 0053); nobody renumbers it by hand.
- The first line is `# NNNN. Title`, and its number must equal the file name prefix.
- Copy [template.md](template.md) to start a new ADR. Every ADR has these sections:
  Status, Date, Context, Decision, Consequences, Alternatives considered.
- Status is one of `proposed`, `accepted` or `superseded by NNNN`.

## Rules

- An ADR is never edited after it is accepted, except for its status.
- To change a decision, write a new ADR that supersedes the old one. Then set the
  old ADR's status to `superseded by NNNN`, where NNNN is the new ADR's number.
- The list of records is not kept by hand. It comes from the files in this folder: list the folder, or open the
  Decisions page of the UI, which reads the title, status and date of each file. Do not add a row for a new ADR
  anywhere in this file (ADR 0234).

The test `AdrStructureTests` in `tests/Autopilot.Core.Tests/Docs` checks these rules.

Numbers of records converted from `DECISIONS.md`: D-001 to D-011 are 0001 to 0011, and D-012 to D-025
are 0015 to 0028, because 0012 to 0014 were taken by new records. Each converted record names its D number
in its Context.
