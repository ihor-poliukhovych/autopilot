# 0285. Removed assertions of an existing test are held for a person

## Status

accepted

## Date

2026-12-28

## Context

ADR 0203 holds a changed assertion of an existing test for a person, but keeps a removed assertion as a plain rejection.
A task that removes a feature has to remove the assertions that covered it. It could not pass the gate at all: a retry gave
the same result, nothing was recorded to approve, and `Allowed assertion changes:` did not apply (issue 1001). Whether a
person could decide depended on the number of assertion lines, not on what was removed.

## Decision

This supersedes the part of ADR 0203 that makes a removed assertion a plain rejection. The rest of 0203 stands.

- When removed or changed assertions of existing tests are the only thing that rejects a change, the gate holds the task for
  a person. The list shows each removed line as `(removed)`, and `autopilot pool approve-assertions` or the Inbox approves it.
- Only a person's approval passes a file that lost assertions. A line `Allowed assertion changes:` in the task text does not,
  because an agent can write a task text. It still works for a file that lost none.
- An approval covers exactly the listed changes. A removed line is recorded with its test method, and one approval covers one
  change: a second equal line removed later, or the same line removed from another test, is held again.
- A removed test method, an added skip or ignore marker and a deleted test file stay a plain rejection. The finding says that
  it cannot be approved and what to do instead: keep the test, or a person makes that change in a commit on the base branch
  and the task runs again. With such a finding, or any other one, nothing is held.
- The green-test step of a pipeline leaves removed assertions, like changed ones, to the gate that follows.

## Consequences

Good: a task that removes a feature can get through, and a person sees every removed line.

Bad: test methods are counted, not matched by name. A change that removes one test method and adds another is held for its
assertions instead of rejected; the person sees the removed lines, not that a method is gone. An approval of equal lines in
one test method does not say which of them was removed.

## Alternatives considered

- Keep the rejection and only say that removed assertions cannot be approved: a task that removes a feature would have no way
  through the gate.
- Hold removed test methods and skip markers too: they take away more than a list of lines shows, so they stay outside what
  one click can allow.
- Let the task line approve removals: the text is not proof that a person decided.
