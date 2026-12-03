# 0034. A gate command that times out is an infrastructure stop, not a task failure

## Status

accepted

## Date

2026-12-03

## Context

Task 694. On 3 Dec 2026 tasks 679 and 685 were parked after two gate rejections each: "Tests failed on a clean checkout"
and "Test count dropped from 5059 to 1778". No test had failed. With four pool slots running at once, the test run of the
branch hit the fixed 30 minute `GateFactsCollector.CommandTimeout`, so two test projects never reported. The gate counted a
slow machine as a broken task and used up the retries. The same record is D-079 in `DECISIONS.md`.

## Decision

A setup, build or test command of the gate that runs out of its time ends the gate with a `GateTimedOutException`, not with
a finding. The pool already treats an error text recognised by `InfrastructureErrors` as an infrastructure stop (task stays
queued, no retry used, pool pause), so the exception text is recognised there. The time is `gate.commandTimeoutMinutes`
(default 30, 1 to 1440, validated like `roles.<role>.timeoutMinutes`). The partial result files of a stopped run are not
read, and a timed out run is never stored as a cached base result.

## Consequences

Good: a loaded machine no longer parks tasks; `tests.pass` and `tests.count` only ever describe a run that finished.

Bad: a test run that hangs for real now pauses the pool for the network wait and is retried, instead of being rejected after
two tries; a person sees it in the pause reason ("The gate timed out after N minutes ...") and the gate log.

## Alternatives considered

Rejecting the change with a clear "timed out" finding and no retry cost: rejected, the change would still leave the queue and
need a person for something the change did not cause.
Retrying the timed out command inside the gate: rejected, it doubles the load on the machine that was already too slow.
