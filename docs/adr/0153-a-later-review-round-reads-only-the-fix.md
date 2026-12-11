# 0153. A later review round reads only the fix since the previous round

## Status

accepted

## Date

2026-12-11

## Context

A review-fix loop can drift: when the reviewer reads the whole change again each round, it finds new things to ask for
and the code moves away from the task's goal. Autopilot already caps the fix rounds of a run (`FixRoundCap`, default 3,
counted across the review step and the gate fix round, ADR 0052 stops earlier when a finding stands). Before this change
a reviewer in round 2 or later got the earlier open findings with their ids (task 774) but still the whole diff.

## Decision

The run folder keeps `reviewed-head.txt`, the commit the last review round read. From the second round on the reviewer gets
the diff between that commit and the current head (the fix diff) plus the open earlier findings, and is told to check those
findings and the new lines, not to re-review the change; it may still flag a problem the fix introduced. With no saved
commit, or one that is no longer in the repository, it reads the whole diff as before. The round cap is unchanged.

## Consequences

Good: later rounds are shorter and stay on the findings; less drift.

Bad: a problem in old code that round 1 missed is less likely to be found in round 2; the final gate review still reads the whole change on a new attempt.

## Alternatives considered

Store the head in `review-rounds.json`: rejected to keep that file's record shape unchanged. Add a second cap: not needed, one exists.
