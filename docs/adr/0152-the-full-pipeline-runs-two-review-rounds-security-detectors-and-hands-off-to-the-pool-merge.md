# 0152. The full pipeline runs two review rounds and the security detectors, and hands off to the pool merge

## Status

accepted

## Date

2026-12-10

## Context

A project could choose the pipeline `full`, but every task on it was parked before any agent worked: its steps `review-1`,
`review-2`, `pool-branch` and `recheck` had no implementation, so `ValidateDefinition` refused the run (issue #473). The gate
step of `full` also names the check `security-detectors`, and nothing ran the detectors in `Gate/Detectors`.

The pool already does what the last two steps describe for `simple`: the draft-pr step publishes the task branch, the pool merges
the published branch into its integration branch and builds and tests the merge result before it keeps it
(`pool.integration.verify`, ADR 0051 and the post-merge check). The merge happens after the run of the pipeline has ended, so a
step of the run cannot do it or check it.

## Decision

- `review-1` and `review-2` are the review step with a `round` parameter: the review is split over two steps. A round before
  the last reviews once; when the reviewer asks for changes, one fix round follows and the next round reads it. The last round
  works like the review step of `simple`: review, and on a request for changes one fix round and the review again, so the gate
  gets a verdict on the final head. A later round whose head the round before approved, with no change since, is skipped. Both
  rounds use the deep reviewer. Every fix round counts against the one cap (`FixRoundCap`, default 3: two review rounds and the
  gate's one). The second opinion runs once, after the last round.
- `pool-branch` is the publish step of `simple` (draft-pr) in a hand-off mode: it publishes the task branch the same way and
  keeps the result; only a failure ends the run there. The pool then merges it into the integration branch exactly as for
  `simple`; nothing in the pool changes.
- `recheck` ends the run with the published result and says in the run log and the result message that the pool builds and
  tests the merge result before it keeps the merge. It does not run a check itself. On the Pipeline page a pool merge of a
  `full` task shows as Pool branch and Recheck: a kept merge is both done; a merge that the check after it undid is Pool branch
  done and Recheck failed, with the reason.
- The gate check `security-detectors` runs the built-in detectors on the lines the change adds: a possible committed secret
  (private key header, AWS access key id, a literal credential assignment), a new package reference that is not allowlisted or
  has a floating version, and a changed `*Controller.cs` with no changed test about access. A possible secret outside
  `gate.testPaths` is a high-risk finding (rule `security.secret`): the gate rejects the change and no fix round follows. The
  other hits, and a possible secret in a test file, are warnings (rules `security.*`) in the gate log and the report.

## Consequences

Good: a project on `full` runs red test, fix, green test, two deep review rounds, the gate with the security detectors and the
pool merge with its check, and ends in the state the pool expects from `simple`. A test makes every registered pipeline use only
implemented steps, so a pipeline that cannot run cannot be offered again.

Bad: the recheck step does not check anything itself, so a run of `full` outside a pool with an integration branch ends like
`simple` (a draft waits for a person). With `pool.integration.verify` set to `changed` and `gate.scope` `full`, the pool skips the
check when the merge result is the tree the gate already built and tested, and Recheck shows done. The secret detector works on
patterns, so a test fixture outside the test paths with a literal password is rejected for a person.

## Alternatives considered

- Refuse `full` until it is built (the issue's second option): rejected by the owner; the steps exist and only need wiring.
- Merge into the integration branch from the pool-branch step: it would duplicate the pool's merge, its lock, its conflict
  handling and its retries, and a merge inside the run could not be undone by the pool.
- Run a second build and test in the recheck step before the merge: it would check the task branch again, not the merge result,
  which only exists after the run.
- Make every detector hit a finding: an empty allowlist would reject every new package, and the controller rule is a heuristic;
  only a committed secret needs a person every time.
