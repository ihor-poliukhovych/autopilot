# 0058. A continued attempt starts from the green commit only when a check failed after it

## Status

accepted

## Date

2026-12-06

## Context

Tasks 696 and 663 passed the gate on 6 December 2026. The next attempt merged the integration branch into the kept
branch and the implementer resolved the conflicts. Then a usage limit or a pool restart stopped the run, and
`RunLeftovers` kept it as the next `autopilot/<id>-attempt-N`. Each following attempt went back to `green-commit.txt`,
dropped the resolved merge and the review-fix work, and resolved the same conflicts again, with a new attempt branch
each time. ADR 0052 says the same thing in its Consequences: the green commit is the start of the next attempt, and a
head after it is only kept on the old branch. That is right when a check failed on the later commits. It is wrong when
nothing judged them bad.

## Decision

1. A check that fails on a head writes that commit to `red-commit.txt` in the run folder: the green test step, the merge
   gate (rejected), the build and tests after a resolved merge conflict, and the checks of a slice that failed twice.
2. A continued attempt (`ChooseContinueStartAsync`) starts from the green commit only when the red commit is a
   descendant of the green commit and an ancestor of the kept head (or the head itself). Otherwise it continues from the
   kept head and logs `continuing from {kept} at {sha}: no check failed after the green commit {green}`.
3. With no green file, or a green commit that is not on the kept branch, nothing changes: the kept branch is the start.

## Consequences

Good: a resolved merge and saved unfinished work survive a restart; the conflict is resolved once.

Bad: a later commit that is broken but never checked (the run died before any check) is carried on; the next checks
find it, and the implementer gets the output as a finding. A red commit that cannot be written (disk error) falls back
to the kept head.

## Alternatives considered

- Keep always starting from green. Rejected: it is the loss of task 696 and 663.
- Always start from the kept head. Rejected: a head that failed its build or tests would be carried on (task 641).
