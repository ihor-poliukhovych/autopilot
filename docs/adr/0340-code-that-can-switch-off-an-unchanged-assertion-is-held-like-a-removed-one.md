# 0340. Code that can switch off an unchanged assertion is held like a removed one

## Status

accepted

## Date

2026-12-31

## Context

`RedTestGuard` holds a changed or removed assertion of an existing test for a person (ADR 0203, 0285, 0303, 0313) and refuses
one of a red test. It compares the text of the assertions. A change can leave that text as it is and still keep the assertion
from running or from failing, by the code before or around it. Such a change gave only the warning that the implementer did not
name the file, and no finding at all when it did, also for a red test file.

## Decision

This extends ADR 0203, 0285, 0303 and 0313.

- In each test method the guard recognises, each assertion is compared with itself in the old version of the test. New flow
  counts when it is one of these:
  - a `return` or a `throw` statement that comes before the assertion, in the test or in a function that holds the assertion,
    together with the conditions around it;
  - an `if`, `else`, `#if`, `#else` or `catch` block that the assertion now stands in;
  - a `catch` of a `try` that the assertion now stands in, unless the clause ends by throwing the same exception again.
- A changed condition counts as a new one. Layout and comments do not count.
- For an existing test this is the finding `existingtest.loosened`, approvable, with one `AssertionChange` per assertion: its
  text, and the added code with the assertion after it. An approval so covers that code, at that assertion, in that test, and
  nothing else. Like a removed assertion, only a person approves it; the line `Allowed assertion changes:` does not.
- For a red test it is `redtest.loosened`, which refuses the change, also when the doubts name the file. Any other setup or
  compile fix of a red test file (a missing `using`, a changed preparation) stays allowed when the doubts name the file.
- The finding takes no other one away. A file in which nothing else was found still has to be named by the implementer
  (`existingtest.unreported`), and in the gate that stays a warning.
- A renamed test is compared by its assertions, as a gone test and a new one.
- C#, Java and scripts are read by brackets and words, Python by indentation (also `raise`, `except`, `pytest.skip(...)`,
  `self.skipTest(...)`), on the text without comments and strings that the reading of the assertions gives.

### What does not count

New test methods, helper methods, code after the last assertion, a `return` that ends only a lambda or a local function, an
`if`, `#if` or `try` that ends before the assertion and holds no `return` or `throw` that can leave the test, and
`x ?? throw ...`.

### Not covered

- Loops, `switch`, `continue`, `break`, `goto`, a condition inside an expression, a call that ends the test
  (`Assert.Skip(...)`), an assertion moved into a function that nothing calls, a promise's `.catch(...)`, a Python `with` that
  suppresses exceptions.
- New flow inside an asserting helper, also one of a red test file.
- Changed input data of a test.
- A test the guard does not recognise by its marker, and a script test inside another function.

## Consequences

Good: a person sees which assertions the added code can switch off, and what that code is.

Bad: a task that makes a test depend on a condition, or edits such a condition, is held although it may be right. A `throw`
is held too, although it mostly makes the test fail. A test file is read once more in each reading.

## Alternatives considered

- Hold every change of an existing test file that adds one of these words: a helper, a lambda or a new test would be held.
- Refuse every change of a red test file, whatever the doubts say: it would remove the allowed fix of a compile error or of a
  wrong setup, which the implementer prompt describes.
- One record per test instead of one per assertion: an approval would then also cover the same code moved further up.
