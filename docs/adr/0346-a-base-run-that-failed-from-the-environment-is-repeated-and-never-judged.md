# 0346. A base run that failed from the environment is repeated and never judged

## Status

accepted

## Date

2027-01-02

## Context

Task 1433. On 1 January 2027 many gates ran at once and the computer ran out of inotify instances (128 for one user on Linux).
On the base commit 870 of 2424 tests failed with the `IOException` about that limit. The gate took this as "the base is red",
stored it in the `gate-base` cache and used it for the next task on the same base. A test that fails on the base does not count
against the branch (ADR 0130), so each of those 870 tests could have hidden a real break.

The same happened to the new tests on the old code (ADR 0191). A new test failed on the inotify limit in the extra slot and again
in the repeat (ADR 0290), and the gate read that as "fails on base (proves the fix)". Only the run in the extra slot was checked.

ADR 0034 already says what to do with a command that runs out of its time: the gate stops and nothing is judged.

## Decision

1. **Signs.** A failure comes from the environment only when it has one of these named signs. They are in one place, `BaseRunProof`.
   - The failure message of a test holds, at the start of a line, an `IOException`, `SocketException` or `Win32Exception` of .NET
     with its text about the inotify limit or "Too many open files". An inner exception that the framework lists counts too.
   - The test platform says that the test host crashed: in the run information of the result file, or in the output when there is
     no result file. The same words in the message of a test are not a sign.
   The number or share of failed tests is never a sign: a change that breaks hundreds of tests is not an environment failure.
2. **The base run.** One such failure makes the whole base run doubtful. It is repeated once in the normal queue. When the repeat
   has such a failure too, the gate ends with `GateTimedOutException`, as for a timeout: no finding, no failure counted, nothing compared.
   The next run goes straight to the gate on the same head. After a second stop on that head the task starts a normal attempt, which
   uses a run of its budget.
   A gate that waits for another task's run of the same base stops with it. The configured run that follows a project-only run
   (ADR 0296) is the one repeat. When only the failing tests run on the base and one meets such a failure, the full base run decides.
3. **The cache.** Such a result is never stored, neither of a base nor of a branch. An older cache entry with failed tests does not say
   why they failed, so it is not used.
4. **The new tests on the old code.** They are repeated once too, and the result that counts is checked as well. With at most 5
   classes the first run is in the extra slot and the repeat in the normal queue (ADR 0290). With more, both runs are in the normal
   slot, one after the other, without waiting in the queue again: the slot is then held for up to twice `gate.commandTimeoutMinutes` for
   each test command. When the repeat gives no usable result (it timed out, too), the first failure still counts. A test that failed
   from the environment is no proof; its class gets the outcome `EnvironmentOnBase`. An assertion that failed in the same run still is
   proof. When nothing else proves the change it is held for a person with `evidence.tests-not-run` (ADR 0336). The same holds for
   a build of the new tests that fails only on the limit of open files.
5. The branch's own run is judged as before. A failure from the environment there is still a failed test.

## Consequences

Good: a computer that is out of something can no longer excuse a broken test, and its result does not reach the next task.

Good: a test that throws such an exception on purpose gains nothing. Its failure used to be proof; now the change waits for a person.

Bad: a base run that fails this way takes twice as long. While the computer stays short, tasks wait in the queue and the pool pauses;
the pause reason names the cause.

Bad: a base whose own code crashes the test host every time stops every gate on it, also that of the change that repairs it. A
person must then merge the repair.

Bad: the same holds for a base test that always throws one of the named exceptions, for example because the code opens too many files. It
blocks every gate on that base, also the gate of the repair.

Bad: a change that repairs a crash of the test host is held for a person when its only proof is that the host crashes on the base.

Bad: other errors of a full computer, such as an assembly that cannot be loaded because no file can be opened, are not recognised.

## Alternatives considered

- Take a large share of failed tests as a sign. Rejected: a real break of hundreds of tests would then be called an environment failure.
- Remove only the failures with the sign and compare the rest. Rejected: on a computer that is out of something the other results
  are doubtful too.
- Reject the change, or stop the gate, when a new test fails on the base only from the environment. Rejected: the first blames the
  change for the computer, and with the second one test that throws such an exception could pause the whole pool.
- Raise the limit of the computer. Rejected as the only remedy: it is a setting outside the repository.
