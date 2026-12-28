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
- The run must stay a proof that a new test fails on the old code, and a failure in the extra slot may come only from the load.
  So only a pass counts from the extra slot at once: every command ended with exit code 0, and the result files are there and
  name no failed test. Every other run, whatever the reason (a failed assertion, a timeout, a crash, a build error, no result,
  a command that could not be started), releases the extra slot and is repeated in the normal queue; only the repeat counts.
- One exception: a command line that the shell refuses is not repeated, because the same line would be refused again. The run
  is then not possible.
- The repeat writes to a new results folder, and only that folder is read for its result, so a result file of the first run that
  could not be deleted never decides it.
- `gate-progress.txt` has a line `<label> test slot: <normal|extra>, waited <n> s` for every test slot taken.

## Consequences

- A small run can run next to a full test step, so the machine may carry one more test step than the limit. The small run is
  short and at most one runs at a time.
- A new test that fails on the old code, which is what the gate expects of it, is now run twice: once in the extra slot and once
  in the normal queue. Such a branch waits for the normal queue as before; only a run that passes on the old code saves the wait.
- The limit of 5 classes is a guess from the measured runs; change it in `SmallRunMaxClasses`.

## Alternatives considered

- Skip the queue for small runs altogether: several small runs at once would load the machine and make failures that only a
  busy machine causes.
- Repeat only a run that proves nothing (a timeout, a crash, no failed test and no compile error) and count a failed test at
  once: a test can also fail only because of the load, for example with a timeout of its own, and the gate would take that as
  proof.
