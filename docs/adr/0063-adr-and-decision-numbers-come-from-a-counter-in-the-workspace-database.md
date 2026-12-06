# 0063. ADR and decision numbers come from a counter in the workspace database

## Status

accepted

## Date

2026-12-06

## Context

Every agent and every Claude session picked "the next free number" for a new record in `docs/adr` and for a `D-`
entry in `DECISIONS.md` from the commit it started on. Parallel work therefore took the same number (two sessions both
took ADR 0058 and D-112). `AdrNumberRepair` (ADR 0053) renumbers a task's record after a merge, but only after the
clash, and only for ADRs; a `D-` clash was fixed by hand.

## Decision

- The workspace database has a table `number_counters` (project, kind, last number); the kinds are `adr` and
  `decision` (migration 026).
- `NumberAllocator.NextAsync` reads and raises the counter in one `BEGIN IMMEDIATE` transaction, so two callers never
  get the same number. The number is always above the highest one in the checkout and in the files of the base branch,
  the `integration/*` branches and the `autopilot/*` task branches (local and remote): `docs/adr/NNNN-*.md` and the
  `## D-NNN` headings of `DECISIONS.md`. A new, lost or behind counter therefore never reissues a used number. The
  git scan runs before the transaction, and the transaction keeps the larger of the counter and the scan.
- `autopilot adr next --project <key> [--kind adr|decision]` prints the number: four digits for an ADR, plain for a
  decision. A number is handed out once; a record that is never written leaves a gap.
- The implementer of a pool run gets exactly the lines `autopilot adr next --project <own key>` (with `--kind adr` or
  `--kind decision`) on its allowed commands, the build's folder first on `PATH` and `AUTOPILOT_WORKSPACE`, and its
  prompt names the command. This extends ADR 0055, whose "the implementer's commands are unchanged" no longer holds for
  this one command. A scheduled run does not get it: it creates no record.
- CONTRIBUTING.md and AGENTS.md tell a Claude session to run the command. `AdrNumberRepair` stays as the safety net for a
  number taken by hand.

## Consequences

Good: numbers are handed out once, for ADRs and decisions alike, so the clash does not happen when agents use the tool.

Bad: a number is used up when asked for, so an abandoned task leaves a gap. The counter is per workspace: a person
working on another machine, or without the command, can still take a used number, which `AdrNumberRepair` then settles
for an ADR. The migration makes the database one version newer, so an older build refuses it ("update Autopilot").

## Alternatives considered

- A lock file in the repository: it is not shared between worktrees on other branches and would be committed by mistake.
- Reserving a number in the task text at triage: the number would be fixed long before the work and clash with later
  tasks anyway.
- Only the after-the-fact repair: it works for ADR files, not for `D-` entries, and costs a merge round.
