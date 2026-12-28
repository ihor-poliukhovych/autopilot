# 0286. A small base test run takes an extra slot and is repeated in the queue when it proves nothing

## Status

accepted

## Date

2026-12-28

## Context

ADR 0262 limits the gate test steps of a workspace (`gate.maxConcurrentTestSteps`, default 1). The run of only the new and changed
tests on the old code (`gate-basetests`) waits in the same queue as a full test step of another gate. On one busy day it waited
9, 11, 43, 17 and 16 minutes (96 in all) for a run of about 2 minutes. ADR 0262 stays as it is; this record is an exception to it.

## Decision

- A `gate-basetests` run that names at most **5 test classes** (`GateTestSlots.MaxExtraClasses`) takes the extra slot and does not
  wait for the normal slots. Every other test step, also a `gate-basetests` run with more classes, uses the normal queue as before.
- The extra slot is one slot for the whole workspace: the lock files `extra-slot-1.lock` and `extra-turn.lock` in the
  `gate-test-slots` folder, held open with no sharing, so the operating system frees them when the process ends. Two small runs
  never run at the same time; the second waits for the first.
- A run in the extra slot proves less, because a machine that is busy with the normal slots can make it fail. When it times out,
  crashes its test host, or fails without a failed test in the results, it is run again once in the normal queue, and only that
  second result decides `evidence.test-change` (ADR 0191). A run with a failed test counts at once. A build that fails is not
  part of the slot; it is judged as before.
- `gate-progress.txt` gets one line per run, `gate-basetests test slot: extra|normal, waited N s`.

## Consequences

- A new test is shown to fail on the old code without waiting behind a full test step of another gate.
- A small run adds some load on top of the normal limit: at most one extra test run at a time.
- A repeated run costs one more short run; it happens only when the first one gave no usable result.
