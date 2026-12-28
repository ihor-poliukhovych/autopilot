# 0301. A conflict update of a published branch runs the full merge gate against the new base

## Status

accepted

## Date

2026-12-28

## Context

ADR 0241 updates a conflicting published branch in its own branch and judges the result only with the project's build and
test commands. A conflict resolved by an agent could remove or skip a failing test, or change an unrelated file, and the
branch was pushed. If auto-merge was on, GitHub merged it when its checks passed. The auto-merge decision was not taken
again (ADR 0288, 0289), and `PoolAutoMergeGuard` looked only after all conflicting tasks of the look were done, so GitHub
could merge the first task's unjudged commit while the others were still updated. A look in a `finally` block used the
token of the work, so a pool stopped right after a push skipped it.

## Decision

- The gate of the update is the merge gate (`PublishedMergeGate`): the facts of the gate (build and tests on clean
  checkouts) and the rules of `MergeGate` (paths, `scope.task-paths`, deleted and skipped tests, test count, size), the
  changed assertions of existing tests and the security detectors. The rules that read the reviewer's verdict and the
  self-review are left out: no new review is made. A finding means nothing is pushed; the detail of the result and the task
  comment name each failed rule by its id.
- The change judged is the task's own: the new base commit against the merged head. A file that changed only on the base
  branch is no finding.
- Right before every push of the update, auto-merge is switched off on the pull request of the branch and the stored decision is
  set to off, as the publisher does (ADR 0288). When it cannot be switched off, or the pull requests cannot be listed,
  nothing is pushed. After an agent resolved a code conflict the reason says that the shipping-risk rating given before the
  conflict does not describe the new code; the person is told with a task signal and a comment. A conflict only in generated files is
  still resolved by code without an agent and pushed when the gate passes.
- The look of `PoolAutoMergeGuard` after the work has its own token and a time limit, so a stopped pool still makes it.

## Consequences

Good: an agent that resolves a conflict cannot weaken tests or leave the task's paths without the update being refused;
auto-merge never stays on for a commit nobody judged, in the window before the guard's look too.

Bad: the update costs a full gate run (build and tests of the base and the branch). A task whose own change always trips a
rule (a risk path, an assertion it changed earlier) is no longer updated in place and is rebuilt as in ADR 0227. A
person's earlier approval of changed assertions is not carried over, so such a task is rebuilt. Auto-merge stays off
after an update until the task is published again.

## Alternatives considered

- Leave the gate as the build and test commands and rely on the project's CI: rejected, CI does not know the task's paths
  or the rule against removed and skipped tests.
- Send every agent-resolved conflict to a rebuild: rejected, it costs a second pull request for a conflict one run resolved.

## Relation to other records

Replaces the sentence of ADR 0241 that the gate is the build and test commands only, and its "bad" consequence about the
missing review evidence; the rest of ADR 0241 stays in force. ADR 0288 and 0289 are applied to this push.
