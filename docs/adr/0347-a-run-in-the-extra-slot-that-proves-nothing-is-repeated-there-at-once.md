# 0347. A run in the extra slot that proves nothing is repeated there at once

## Status

accepted

## Date

2027-01-02

## Context

ADR 0290 gives a small run of the new tests on the old code (`gate-basetests`) an extra test slot. A failure there counts at once only
when `BaseRunProof` knows it as an assertion or a compile error. Every other run was repeated in the normal queue.

Task 1434 looked at one day: 16 repeats took 1883 seconds, and 1666 of them were spent waiting for the normal slot. Most messages were
plain error output of Node tests, which no rule knows. In all 43 repeats of 8 projects the exit code was the same as before.

More message forms would not end this: each tool writes its own. Two runs that fail in the same way say more than the form of a message.

## Decision

This replaces the sentence of ADR 0290 that everything else is repeated in the normal queue. The rest of ADR 0290 stays: what counts at
once, also a first run that passes, the limit of 5 classes, and one small run at a time.

1. A run in the extra slot that proves nothing by the rules of `BaseRunProof` is repeated at once, in the same slot.
2. The repeat is accepted only when both runs failed **in the same way**. A repeat that passes differs from the first run, so it does not
   count.
3. Otherwise the slot is released and the run goes to the normal queue. Only that result counts, and it is checked for failures from the
   environment (ADR 0346).

**In the same way** (`SameFailure`) means all of this:

- The same tests ran, by class and name with the arguments, and each had the same outcome.
- Each failed test has a message, and both messages are equal, letter by letter, after these parts are taken out: a time of day with its
  date, or in brackets at the start of a line; the time a test took, only on a line of a test reporter (`✖ name (12 ms)`, `duration_ms 12`);
  the first name under the folder for temporary files, when it is a folder or looks generated, and the results folder of the run; the port
  after a local address or after the word "port"; a GUID and the process id after "(node:" or "pid"; a memory address (`0x` with at
  least 9 digits, so an error code stays).
- Neither run has a sign of ADR 0346, ran out of time, crashed, was aborted, or met an error of the build tools.
- No failed test names a timeout, a cancelled task or a wait that gave up ("gave up", "waiting for", "within 5 s"). A busy computer makes
  the same timeout twice.
- No failed test names a shortage (`EMFILE`, `ENFILE`, `ENOSPC`, `ENOMEM`, "too many open files", "no space left", "cannot allocate memory",
  inotify, file watchers) or exit code 137 or 143, and the test command did not end with such a code. This list is wider than the signs of
  ADR 0346 and is used only here: a wrong hit costs the wait for the normal queue, nothing more.

Everything else is a difference: a bare number, a measured time or duration, another order of lines, a date, a short id, a message of more than 50,000
characters, and a message that cannot be compared in time.

A first run that can never be half of such a pair goes to the normal queue without the repeat at once.

**Time.** All runs in the extra slot share one `gate.commandTimeoutMinutes` (default 30). The repeat gets what the first run left, and is not
started when the first run took more than half. So a gate holds the extra slot for at most that time, and not for twice as long.

`gate-progress.txt` says that the run is repeated at once, and why the repeat was or was not accepted.

## Consequences

Good: most failing runs of new tests no longer wait for the normal slot. A new test tool needs no new rule.

Bad: both runs are close in time and on the same busy computer. A failure that only the load causes, and that names no timeout or shortage, can come
twice with the same message and then counts as proof. In the normal queue it was less likely.

Bad: a test whose message holds something else that changes, such as a random name, costs one more run than before.

Bad: the extra slot is held for two runs, so another small run can wait longer.

## Alternatives considered

- Teach `BaseRunProof` the forms of Node and others. Rejected: the list never ends, and a wrong entry accepts a failure after one run.
- Accept equal exit codes. Rejected: two different failures have the same exit code.
- Accept a repeat that passes, as ADR 0290 accepts a first run that passes. Rejected: the two runs differ, so neither is trusted. A change
  could be refused because of one lucky pass.
- Take out every number. Rejected: an expected and an actual value are numbers too.
