# 0247. A required second opinion that did not run is shown and holds auto-merge

## Status

accepted

## Date

2026-12-20

## Context

Issue 832, task 1168. ADR 0014 says a failed or unparsable second opinion is logged and skipped. The pull request then looks
like one whose second read found nothing, so a person, or the opt-in auto-merge of ADR 0235, can merge a risky change that had
one review instead of two. A person chose option A: a new record, and build all of it.

## Decision

This record replaces the last rule of [0014](0014-second-opinion-reviewer.md) ("a failed or unparsable second opinion is logged
and skipped") for a second opinion that is required, that is when `secondOpinion.enabled` is true and the task's triage risk is
at least `secondOpinion.minRisk`. The rest of 0014 stands. It adds a fourth condition to
[0235](0235-opt-in-auto-merge-of-pull-requests-without-risk-paths.md). Both records keep their text.

- If the call fails (model unavailable, usage limit, any runner error) or its output cannot be parsed, the run records a
  not-run second opinion with the reason: `Evidence.SecondOpinionNotRun`, and `second-opinion.json` in the run folder holds
  `{ "notRun": true, "model", "reason", "usageLimit", "retryAt" }`. The run is still published; the opinion is advice.
- The pull request body (`PULL_REQUEST.md` and the GitHub body) and the task page show "Second opinion: not run: <reason>".
- No other model is called in place of the configured one.
- Auto-merge: the fourth condition of 0235 is that no required second opinion is not-run. `AutoMergeRules.WhyNot` then returns
  "not auto-merged: Second opinion: not run: <reason>; a person reads the change without it", and the github publisher does not
  mark the pull request ready or turn on auto-merge.
- After a usage limit the second opinion is retried once, before the gate, after the limit's reset time (30 minutes when the
  message names none; a reset more than 6 hours away is not waited for). If it runs, its result is shown and auto-merge is judged
  as normal; if it fails again it stays not run. Other failures are not retried.
- With the second opinion off, or the task's risk below `minRisk`, nothing changes.

## Consequences

Good: a person and the auto-merge can tell a second read that found nothing from one that never happened.

Bad: the retry waits inside the run for at most 6 hours, holding the pool slot; a limit that resets later is not retried, and
the pull request says not run.

## Alternatives considered

- Retry in a later pool pass, as the master review does (ADR 0214): more machinery for a step that runs inside one pipeline run.
- Fall back to another model: rejected; the second read exists to be on a different model than the first.
