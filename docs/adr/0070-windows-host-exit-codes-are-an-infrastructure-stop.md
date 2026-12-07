# 0070. Windows host exit codes are an infrastructure stop, not a task failure

## Status

accepted

## Date

2026-12-07

## Context

Task 819. On 2026-12-07 the host killed or starved child processes: git and Claude Code ended with 0xC0000142
(STATUS_DLL_INIT_FAILED, -1073741502) or 0xC000013A (STATUS_CONTROL_C_EXIT, -1073741510). Within three seconds six
tasks were marked failed or Interrupted and parked, and each used up an attempt. Nothing in the tasks caused it.

## Decision

An error that names one of the two exit codes (`HostFailures`) is an infrastructure stop, as in ADR 0034 and 0037:

- The task is tried again after the pauses of `pool.onFailure.steps.transientLock`, without using a retry. A run it had
  reserved is given back.
- When a second task meets such a code within 60 seconds, the pool pauses for 5 minutes and the tasks stay queued.
  A single task whose free tries are used up pauses the pool too, at most `pool.onFailure.maxHelperPauses` times; then
  it is parked with the code `HostFailure`.
- `HostFailure` is an infrastructure park the re-check puts back after each park. Migration 027 gives it to tasks
  already parked with these codes.

## Consequences

Good: a host problem no longer uses attempts or fills the inbox.

Bad: a task whose own build or test process ends with one of these codes and reports it as the run's error is also tried
again, bounded by the pauses and the re-check's daily cap. The 60 seconds and 5 minutes are not settings.

## Alternatives considered

- A new `pool.onFailure.steps` kind: one more setting for a case that needs no tuning; the lock waits fit.
- Pause on the first failure: one stray Ctrl+C would stop every slot.
