# 0068. After a resolved conflict only the build runs; the gate runs the tests

## Status

accepted

## Date

2026-12-07

## Context

D-065: when a continued attempt conflicts with the base, an implementer run resolves it and then build and tests run
in the worktree. The merge gate later builds and tests the same tree on clean checkouts. On task 798 each conflict
cost about 18 minutes for a test run whose answer the gate was going to produce again.

## Decision

The check after a resolved conflict runs only `commands.build`. A build failure is a finding for the next implementer
round, as before. The tests are left to the merge gate: a failure there gets the gate's fix round with the failing
output, and after that the rejection's findings go to the next attempt. This replaces the "and tests" of D-065 and of
the delta attempt in ADR 0056; the rest of both stays.

## Consequences

Good: one test run less for every resolved conflict, and nothing the gate decides on has changed.

Bad: a test broken by the resolution is found later, after the reviewer has read the change. Its fix uses the gate's
one fix round after a tested gate, where before it had an implementer round of its own.

## Alternatives considered

- Let the gate reuse the test result of the check after the merge when the tree hash is the same: the gate would then
  trust a run in the agent's worktree, with its ignored files and build output, instead of a clean checkout, and it
  would not have the counts and the base comparison its test rules read. More code, and a weaker gate.
