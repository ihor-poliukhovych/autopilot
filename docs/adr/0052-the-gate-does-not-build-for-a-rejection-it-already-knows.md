# 0052. The gate does not build for a rejection it already knows, a cut-off test run is not judged, and waiting is not the task's time

## Status

accepted (decision 2 is replaced for a fix round that commits nothing by [0239](0239-an-unchanged-fix-round-is-rerun-once-with-the-finding-first.md))

## Date

2026-12-06

## Context

Task 762 ran for about 13 hours on 5 and 6 December 2026. Its implementer could not delete a file (fixed since by ADR
0049) and wrote "I did not fix the finding" in its self-review. The reviewer said RequestChanges on that very commit.
The gate still built and ran the full suite, 40 to 60 minutes, and then rejected with `tests.pass` and
`evidence.review`. The pool started the same round three times. Three facts stand behind this.

- The gate reads the reviewer's verdict as evidence (`evidence.review`), but only after it has built and tested. A
  verdict that is not Approve rejects the change whatever the build says, so the hour bought nothing.
- When the gate's test process was killed by hand, the gate reported "[tests.count] Test count dropped from 5929 to
  5208" and the pool master passed it on as "check that every test project builds". The count of a run that was cut
  off is not a fact about the branch. ADR 0034 already covers a command that runs out of `gate.commandTimeoutMinutes`;
  a process that ends early for another reason was not covered.
- The gate step started at 11:02 UTC and its own tests at 11:29: it waited for the gate of task 779, which was
  building and testing the same base (D-035). Those 27 minutes counted against the task's 24 hours (ADR 0046).

The fix round cap (`FixRoundCap`, one counter for the review step and the gate) limits how many rounds a run gets. It
does not see a round that made no progress.

## Decision

1. **Known rejection.** Before the gate collects build and test facts it asks its own rules, on facts that say "nothing
   was run", whether the reviewer's verdict alone rejects the head. If it does, the gate decides on the evidence and the
   diff only. The gate log, the run log, `REJECTED.md` and `gate.json` (`notBuiltOrTested`) say "not built or tested:
   the reviewer did not approve this head". Size, path, risk and evidence rules still run; rules about a build or test
   run do not. A gate that passes can never come from facts that say "not run". A head the reviewer approved is built
   and tested exactly as before.
2. **A finding that stands ends the rounds.** When a fix round for the reviewer's findings commits nothing, the head is
   the one the reviewer already read: the run ends at once, without another review, gate or round. The same holds when
   the implementer lists the finding in the new `notFixed` field of its answer and the reviewer still asks for changes.
   The run is rejected with a reason for a person, and the pool parks the task (`FindingStands`) without a master run
   and without a retry. This is the same stop as the round cap, with its own reason in `review-rounds.json`. A fix
   round after an untested gate has its own count of one and counts against the same cap, so a test failure found
   later still gets its round.
3. **Cut-off test run.** A branch test command that fails while the result files it left name no failed test did not
   finish. The first time in a run, the gate stops with an infrastructure error like a timeout: no finding, no retry
   used, and the next run goes straight to the gate again. A second time in the same run it is the finding
   `tests.cut-off`. In neither case is `tests.count` or `tests.pass` reported, the result is not cached, and the finding
   gets no fix round.
4. **Waiting time.** The time a gate waits for another task's result of the same base is measured. It is written to the
   gate log and the run log, stored as a step of its own (`gate-wait`), and left out of the task's hours.

## Consequences

Good: a head without approval costs seconds at the gate, not an hour. A finding the agents cannot close reaches a
person after one round instead of three attempts. A killed or crashed test run no longer produces a false count drop
or a false task for the next implementer. A task is not charged for another task's gate.

Bad: a head the reviewer rejected is not built, so no green commit is recorded for it; the next attempt then starts
from the kept branch as it is. A reviewer that asks for changes wrongly now costs the build one round later. A test
process the branch itself kills gets one free gate run before it is a finding. The implementer's `notFixed` is its own
word; it only ends the rounds together with the reviewer's verdict, or stops a second gate run after a test fix. The
pipeline page does not show the `gate-wait` step yet, and its Gate chip still spans the wait.

## Alternatives considered

- Read "did not fix" from the self-review's summary text. Rejected: free text, any wording slips through.
- Count the round after an untested gate as the gate's one fix round. Rejected: a change with a review finding and a
  failing test would lose the round for the test.
- Make every cut-off run a finding at once. Rejected: that is the false signal of task 762 under another name; a kill
  by hand or a crash of the machine says nothing about the change.
- Make every cut-off run an infrastructure stop. Rejected: a branch that crashes its own test process would stay in
  the queue for ever.
- Stop the task's clock for the whole gate. Rejected: the gate's own build and tests are the task's time.
