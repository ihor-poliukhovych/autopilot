# 0209. The same unrecognised runner error in two tasks within an hour pauses the pool

## Status

accepted

## Date

2026-12-17

## Context

An agent failure of kind `AgentFailureKind.Other` that `InfrastructureErrors` does not recognise fails the attempt and uses
a retry (ADR 0043: the kind is additive and the text stays; ADR 0046: a task has a total budget; ADR 0127: only a usage limit
and the classified account problems pause the pool). Task #1074 asked whether such an error should pause the run instead. A
person decided: keep failing the task, but notice when the runner itself is probably broken, that is, when one text fails
several tasks.

## Decision

This amends ADR 0043, 0046 and 0127. An unrecognised error still fails the attempt and uses a retry, with one addition:

- **Rule.** When the same error text fails two different tasks within one hour, the unattended pool pauses. The text is the
  first useful line of the failure message (`AgentFailure.FirstUsefulLine`), compared ignoring case and spacing.
- **What counts.** Only a failed implementer run whose kind is `Other` and that `InfrastructureErrors` does not classify.
  Usage limit, sign-in and every other classified infrastructure failure keep their handling and are not counted.
- **Never counted.** Failures whose Claude Code subtype the task itself causes: `error_max_turns`, `error_max_budget_usd`
  and `error_max_structured_output_retries`. The same task failing twice does not count either, nor do two tasks more than
  an hour apart.
- **The pause.** A pool-set pause (not a person pause) with a retry time and the event `PauseInfrastructure`. Its reason
  quotes the text, so the Inbox shows it as the "paused" item. The second task's failure pauses instead of using a retry.
  The pause ends like any infrastructure pause: at its retry time (the network wait of `pool.onFailure`), by "Resume now" or
  `autopilot pool resume`. After it ends, the text is counted anew.
- **Memory.** The counter lives in the running pool, not in the database. A restart forgets it.

## Consequences

Good: a broken runner or an unknown new Claude Code error stops burning the retries of every task, and a person sees the
text. Single odd failures behave as before.

Bad: two unrelated tasks that happen to fail with an identical line pause the pool for the wait time; a person can resume
at once. The counter is lost on restart.

## Alternatives considered

- Pause on the first unrecognised error: one bad task would stop the whole pool (rejected by the person).
- Add each new text to `InfrastructureErrors`: needs a code change after the damage is done.
- Store the counter in the workspace database: more state for a rare, short-lived signal.
