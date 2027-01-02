# 0290. A small base test run uses an extra gate test slot

## Status

accepted (the rule that a run which proves nothing is repeated in the normal queue is replaced by [0347](0347-a-run-in-the-extra-slot-that-proves-nothing-is-repeated-there-at-once.md))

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
  So a run there counts at once only when it proves something about the code (`BaseRunProof`): every command passed, every
  failed test failed on an assertion, or a C# compile error (`error CS`) stopped the build of the tests.
- An assertion is recognised from the failure message: xUnit `Assert.X() Failure`, NUnit `Expected: ` or `Assert.That(` with a
  `But was:` line, MSTest `Assert.X failed.`, `CollectionAssert.X failed.` and `StringAssert.X failed.`. The whole message is
  read. A message of the test's own is not recognised, unless it is written in the form of one of these.
- Not counted, because they hold or may hold another exception, such as a timeout: a message that names an exception type as the
  actual value (`Actual:`, `But was:`, and xUnit's `Collection:`, `Value:` and `String:`) or lists an inner exception, xUnit
  `Assert.All`, `Assert.Collection`, `Assert.Multiple` and "Exception thrown during comparison", MSTest `Assert.IsNull`, and any
  assertion about a thrown exception's type.
- Everything else releases the extra slot and is repeated in the normal queue; only the repeat counts: a timeout, a test host
  that crashed or a run that was aborted, a `TimeoutException`, a cancelled task or any other exception, one such failure among
  several, a message that is not recognised (also a message of the test's own, as xUnit and NUnit write it), no or unreadable
  result files, a command that could not be started, a `MSB`, `NETSDK` or `NU` error, and the compiler errors about files it
  could not open, read or write (CS0006, CS0009, CS0016, CS1504, CS2012). When in doubt the run is repeated.
- A compile error counts at once, with the outcome the normal queue gives it: the run was not possible. "Does not build on
  base" is recorded only for the build step.
- One exception: a command line that the shell refuses is not repeated, because the same line would be refused again. The run
  is then not possible.
- The repeat writes to a new results folder, and only that folder is read for its result, so a result file of the first run that
  could not be deleted never decides it.
- `gate-progress.txt` has a line `<label> test slot: <normal|extra>, waited <n> s` for every test slot taken.

## Consequences

- A small run can run next to a full test step, so the machine may carry one more test step than the limit. The small run is
  short and at most one runs at a time.
- A new test that fails on the old code on an assertion, which is what the gate expects of it, does not wait for the normal
  queue. One that fails there in another way (an exception of the code, a message of its own) runs twice and waits as before.
- What is left: an assertion that waits (`Assert.True` on a wait, `Assert.InRange` on an elapsed time) still counts when only the
  load made it fail, and so does one that compares something a caught exception left behind, such as its message. This is more
  likely in the extra slot than in the normal queue, because the extra slot often runs beside a full test run.
- The limit of 5 classes is a guess from the measured runs; change it in `SmallRunMaxClasses`.

## Alternatives considered

- Skip the queue for small runs altogether: several small runs at once would load the machine and make failures that only a
  busy machine causes.
- Count every failed test at once and repeat only a timeout, a crash or a run without a failed test: a test can also fail only
  because of the load, for example with a timeout of its own, and the gate would take that as proof.
- Count only a pass at once and repeat every failed run: a new test is expected to fail on the old code, so most runs would
  run twice and wait for the normal queue after all.
