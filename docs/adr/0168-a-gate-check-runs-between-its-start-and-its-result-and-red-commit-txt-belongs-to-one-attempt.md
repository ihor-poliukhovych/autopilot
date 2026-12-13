# 0168. A gate check runs between its start and its result, and red-commit.txt belongs to one attempt

## Status

accepted

## Date

2026-12-13

## Context

The pipeline page showed the first gate check with no result as the running one ([ADR 0158](0158-the-pipeline-has-five-steps-with-a-who-badge-per-sub-step.md)).
The branch's build and tests report their results while they run, but the gate then builds and tests the base too, which
can take minutes. For that time Scope showed as running, and Scope, Security and Evidence turned green together at the
end. The gate log held nothing for the page to show in between.

[ADR 0058](0058-a-continued-attempt-starts-from-the-green-commit-only-when-a-check-failed-after-it.md) keeps in
`red-commit.txt` the last head a check failed on. A retry reads it to choose its start. The file then still held the
rejected run's commit while the retry ran, so a reader took the rejected run's head for the retry's.

## Decision

- `gate-checks.txt` holds a line when a check starts, `Check=running`, and one when it ends, `Check=passed` or
  `Check=failed rules`; the last line of a check wins. The build and the tests of the branch write the start line when
  their commands start; the checks the gate rules decide (Scope, Security, Evidence) start and end together.
- The page shows a check as running only when it has a start line and no result. While the gate runs and no check does,
  the gate stays the current step and its checks wait. A file with no start line, as an older build wrote it, keeps the
  old reading: the first check with no result runs.
- `red-commit.txt` belongs to one attempt. The retry reads it to choose its start (ADR 0058, unchanged), then the pipeline
  deletes it, also on a clean start; only a check that fails on the retry's own head writes it again. The file never holds
  the head of an earlier attempt while the retry runs. The red-test commit of a step is not a failed check and is still
  recorded as `DiffScopes.RedTest`, not in this file.

## Consequences

Good: each check's dot changes when the check starts and when it ends, and the page no longer claims a check runs while
the base is built.

Bad: a retry that stops before any check judged its head has no red commit, so the attempt after it continues from the
kept head, which is what ADR 0058 prescribes when no check failed.

## Alternatives considered

- Write the retry's red-test commit into `red-commit.txt`: the retry reads the file to choose its start, so a head no check
  judged bad would send the next attempt back to the green commit and drop the work after it.
- Keep a `red-commit.txt` per attempt in a folder of its own: the file has one reader, which needs only the current one.
