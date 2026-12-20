# 0234. The ADR list is not hand-kept, and generated reference files stay regenerated in the task branch

## Status

accepted

## Date

2026-12-19

## Context

Issue 779, task 1144. Every pool task that adds an ADR appended a row to the index in `docs/adr/README.md`. Two such
tasks touch the same place, and on one day four of five conflicting pull requests conflicted there. ADR 0053 gave the
index the `merge=union` attribute so that appended rows would not conflict, but rows still collided and came out of
order. `docs/CLI.md` is also a hot file, regenerated from `--help` in each task branch (#659).

## Decision

- The ADR list is not kept by hand. `docs/adr/README.md` keeps the format and the rules and no table of records. The
  list comes from the files in `docs/adr`: the Decisions page and the folder listing read the title, status and date
  of each file. A task that adds an ADR adds only its own `NNNN-*.md` file, so two tasks no longer touch a shared line.
- This supersedes the part of ADR 0053 that says the index gets the `merge=union` attribute and that a new record is
  added to the index. The renumbering of a task's record by the pool (the rest of ADR 0053) is unchanged.
- Generated reference files such as `docs/CLI.md` stay regenerated in the task branch (#659, `GeneratedFiles`,
  `AutopilotPipeline.Regenerate.cs`). There is no integration branch for this project (pull requests go straight to
  main), so regenerating only after a merge would leave main stale. A conflict in such a file is resolved by
  regenerating it when the branch is updated (task 1146).

## Consequences

Good: two branches that each add one ADR merge one after the other without a conflict. Bad: the list of records is no
longer readable in one Markdown file; a person lists the folder or opens the Decisions page.

## Alternatives considered

- Generate the list into a file with a test that fails when it is stale: rejected, the generated file would be a
  new hot file with the same conflicts.
- Regenerate `docs/CLI.md` only on main after a merge: rejected, main would be stale until then.
