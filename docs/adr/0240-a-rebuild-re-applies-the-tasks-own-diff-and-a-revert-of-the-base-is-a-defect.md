# 0240. A rebuild re-applies the task's own diff, and a revert of the base's later work is a pipeline defect

## Status

accepted

## Date

2026-12-20

## Context

ADR 0086 rebuilds a kept attempt branch from the base when it changed files outside the task's paths. The rebuild took
whole files from the old attempt with `git checkout <kept> -- <file>`. Those copies were as old as the attempt's merge base,
so the new attempt's diff against the base undid what other tasks had merged since (tasks 1134, 1139 and 1147: index rows
of `docs/adr/README.md`, the `JobDefaults.WorkingDirectory` arguments, the ADR 0230 feature). Only the reviewer caught it,
each time at the cost of a fix round and a full gate.

## Decision

- A rebuild re-applies the task's own change: `git diff --binary <merge base> <kept head>` limited to the allowed files,
  applied on the current base with `git apply --3way`. No whole file is checked out from the old branch. When the patch does
  not apply cleanly, the rebuild fails like any rebuild failure: a run-log line says so and the base is merged as usual.
- A rebuilt attempt writes `rebuild-origin.txt` (old merge base, kept head) into the run folder.
- Before the first review of a head, and so before the gate, the pipeline reads the diff against the base. A removed line that
  the base added after the old merge base, and that the task's own diff did not touch, is a pipeline defect. The log names the
  files; the implementer gets one fix round with the file list as an open finding. A head that still reverts is rejected
  with the file names, and the reviewer does not run for it. The check is skipped when the head does not contain the base.

## Consequences

- A rebuild keeps the base's work in the files it touches, and the diff against the base holds only the task's own lines.
- A revert of merged work no longer reaches the reviewer.
- A task that changes a base line on purpose, without the old attempt having changed it, is stopped once and goes to a person.

## Alternatives considered

- Cherry-pick the old attempt's commits. Rejected: they also hold files outside the task's paths, and a conflict stops at the first commit; one limited patch is simpler.
- Keep the whole-file checkout and leave reverts to the reviewer. Rejected: it cost a fix round and a full gate in three tasks.
- Check only before the first review. Rejected: a fix round can revert base work too, so the check runs before every review of a new head; a later head is rejected at once, with no extra fix round.
