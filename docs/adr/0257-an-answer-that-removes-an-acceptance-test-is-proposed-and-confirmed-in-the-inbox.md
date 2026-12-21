# 0257. An answer that removes an acceptance test is proposed and confirmed in the Inbox

## Status

accepted

## Date

2026-12-21

## Context

A person answers a triage question with "remove this acceptance test from the item". The answer is written into the task text, but
the test stays in the acceptance list, so the publisher refuses the passed change as "not covering" it, the pool master writes a
note asking for it, and triage parks the task again. The task loops (issue 1171, part of 829). An earlier attempt removed the
tests in code; the owner decided that code must never remove a person's acceptance test on its own.

## Decision

- Triage may propose a removal: the optional field `removeAcceptanceTests` of its output lists the numbers (from 1) of the
  acceptance tests a recorded answer asks to remove. The prompt text is in `triage.md`, the field in `triage.schema.json`. Code keeps
  only numbers that name an existing test, and only for the text the triage was made from.
- A proposal changes nothing. The tests stay in the task's list. The Inbox shows the proposal as its own item (kind `at-removal`) with
  the tests and one button, the way held assertion changes are approved (ADR 0203). A person or the pool master confirms it
  (`POST inbox/at-removal/{id}/confirm`; the master's use is stored as a decision with its reason).
- Only the confirmation removes exactly the proposed tests, in one update: the task's history names the removed tests, and the task
  text gets one line per removed test (`Acceptance test N removed (confirmed by ...): <text>`).
- Until it is confirmed, a test that is proposed for removal does not hold a change back: the publisher does not refuse the change for
  it, the gate's acceptance fix round does not ask for it, and the pool master's note for the next attempt that names it is not
  written. The task waits in the Inbox instead of looping.

## Consequences

Good: no loop, and no acceptance test of a person leaves the list without a person's or the master's confirmation. The change that
did not cover the test is published; the Inbox item stays until the proposal is confirmed.

Bad: a change can be published while a proposed-removed test is still uncovered. The proposal is only valid for the task text it was
made from; an edit of the text makes it disappear until triage proposes again.

## Alternatives considered

- Code removes the tests when triage names them: rejected by the owner; a wrong triage answer would delete a person's test.
- Keep treating the test as not covered until a person edits the list by hand: this is the loop.
