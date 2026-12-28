# 0290. A small base test run uses an extra gate test slot

## Status

accepted

## Date

2026-12-28

## Context

ADR 0262 limits the gate test steps to `gate.maxConcurrentTestSteps` (default 1), also for `gate-basetests`, the run of only the
new and changed tests on the old code. That run takes about 2 minutes, but on one busy day it waited 9, 11, 43, 17 and 16
minutes (96 in all) behind full test steps of other gates. ADR 0262 stays as it is; this record adds one exception.

## Decision

- A `gate-basetests` run whose filter names at most 5 test classes (`GateTestSlots.SmallRunMaxClasses`) is a small run. It takes
  the extra slot, a lane of its own (`GateTestSlots.Extra`, file `gate-test-slots/extra/slot-1.lock`), and does not wait behind
  the normal slots. At most one small run holds the extra slot in a workspace at a time; with the slot folder this holds between
  processes too.
- A `gate-basetests` run without a filter or with more than 5 classes, and every other test step, use the normal slots and
  `gate.maxConcurrentTestSteps` as before.
- The run must stay a proof that a new test fails on the old code. A result from the extra slot that says nothing counts for
  nothing: a timeout, a crashed test host, or a failure with no failed test in the result files and no compile error. Such a run
  releases the extra slot and is repeated in the normal queue; only the second result counts.
- `gate-progress.txt` has a line `<label> test slot: <normal|extra>, waited <n> s` for every test slot taken.

## Consequences

- A small run can run next to a full test step, so the machine may carry one more test step than the limit. The small run is
  short and at most one runs at a time.
- A small run that is repeated costs one more run, in the normal queue.
- The limit of 5 classes is a guess from the measured runs; change it in `SmallRunMaxClasses`.

## Alternatives considered

- Skip the queue for small runs altogether: several small runs at once would load the machine and make failures that only a
  busy machine causes.
