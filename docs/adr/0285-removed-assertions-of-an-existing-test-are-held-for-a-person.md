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
- An approval covers exactly the listed changes. Every changed or removed line is compared within its own test method and
  recorded with the name of that method, and one approval covers one change: a second equal line removed later, or the same
  line removed from another test, is held again. A record stored before test names (no name and no
  mark that the test was not identified) still covers its change in a file that lost no assertion.
- A test method is known by its name, its parameters and its class or suite, so an approval for one overload does not pass
  another. A method whose parameters changed is still the same test when it is the only one of its name without an exact
  counterpart on each side. A JavaScript test is known by its title, also the title that follows a table written over several
  lines. A test whose name cannot be told from another one (no title found, or the same title twice) is listed without a test
  name. So are two tests with the same title, and a line outside every test that is recognised (a title on the line after
  `test(`, a table written as a tagged template). Such a record says that its test was not identified and holds a hash of
  the file as it was and as it became: its approval covers that change of the file only, never a named test, and any other
  state of the file is held again. When a test of the old file no longer exists and the change is
  held (another test was added, so no method count fell), the hold says so: it names each such test with "this test method
  no longer exists", also a test that had no assertion line to list, in the park reason, the command output, the task comment
  and the Inbox. A renamed test reads the same way. A test removed with none added stays a plain rejection, and a rename that
  keeps every assertion line in the file is not held.
- A hold ends when a new run of the task starts, and when the pool parks the task for another reason. A pool parks a held
  task with the assertion reason whether it is unattended or not, so the approval works in both modes. An attended
  pool therefore counts such a task as parked, not rejected, and the held task alone no longer makes `pool run` exit with
  a failure. It raises `NeedsHuman`, not `Failed`, for webhooks and tracker sync, as in an unattended pool.
- A removed test method, an added skip or ignore marker and a deleted test file stay a plain rejection. The finding says that
  it cannot be approved and what to do instead: keep the test, or a person makes that change in a commit on the base branch
  and the task runs again. With such a finding, or any other one, nothing is held.
- The green-test step of a pipeline leaves removed assertions, like changed ones, to the gate that follows.

## Consequences

Good: a task that removes a feature can get through, and a person sees every removed line.

Bad: a change that removes one test method and adds another is held for its assertions instead of rejected, and a person
decides it with the list. Moving assertions between tests is noticed only when the file also loses or changes one; then the
moved lines are listed as removed from their old test. An approval of equal lines in one test method does not say which of
them was removed. Not covered, both pass as they did before when a test is removed next to an added one and no assertion
line of the file is lost or changed: a removed test whose only check is not counted as an assertion (`mock.Verify(...)`), and
a removed test next to a new one with the same assertion text in a method that does not exist in the old file under another
name. The methods are found by reading brackets, not by parsing.

## Alternatives considered

- Keep the rejection and only say that removed assertions cannot be approved: a task that removes a feature would have no way
  through the gate.
- Hold removed test methods and skip markers too: they take away more than a list of lines shows, so they stay outside what
  one click can allow.
- Let the task line approve removals: the text is not proof that a person decided.
