# Architecture decision records

This folder holds the architecture decision records (ADRs) of Autopilot. An ADR records one
decision: why we made it, what we chose, and what it costs.

## Format

- Each ADR is one file named `NNNN-short-title.md`, where `NNNN` is a four-digit number
  (for example `0001-local-task-store.md`).
- Numbers are unique and never reused. A new ADR takes the next free number.
- The first line is `# NNNN. Title`, and its number must equal the file name prefix.
- Copy [template.md](template.md) to start a new ADR. Every ADR has these sections:
  Status, Date, Context, Decision, Consequences, Alternatives considered.
- Status is one of `proposed`, `accepted` or `superseded by NNNN`.

## Rules

- An ADR is never edited after it is accepted, except for its status.
- To change a decision, write a new ADR that supersedes the old one. Then set the
  old ADR's status to `superseded by NNNN`, where NNNN is the new ADR's number.
- Add every ADR to the index below.

The test `AdrStructureTests` in `tests/Autopilot.Core.Tests/Docs` checks these rules.

## Index

| Number | Title | Status | Date |
|--------|-------|--------|------|
| [0012](0012-issue-loop-trust-rules.md) | Issue loop trust rules | proposed | 2026-11-30 |
| [0013](0013-event-log-per-task.md) | Event log per task | proposed | 2026-12-02 |
| [0014](0014-second-opinion-reviewer.md) | Second-opinion reviewer on a different model | accepted | 2026-12-02 |
