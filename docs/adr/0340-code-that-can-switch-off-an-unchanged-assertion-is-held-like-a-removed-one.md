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
  - a `return`, a `throw` statement or a call of a test framework that ends or skips the test, before the assertion, in the test
    or in a function that holds the assertion, together with the conditions around it;
  - an `if`, `else`, `#if`, `#else` or `catch` block that the assertion now stands in;
  - a `catch` of a `try` that the assertion now stands in, unless the clause ends by throwing the same exception again;
  - a `return` or a `throw` in the `finally` of a `try` that the assertion now stands in.
- A `throw` inside a `try` is left out only when a clause without a filter takes every exception.
- A changed condition counts as a new one. Layout and comments do not count.
- For an existing test this is the finding `existingtest.loosened`, approvable, with one `AssertionChange` per assertion: its
  text, and the added code with the assertion after it. An approval so covers that code, at that assertion, in that test, and
  nothing else. Like a removed assertion, only a person approves it; the line `Allowed assertion changes:` does not. As with
  a removed assertion, that then holds for every assertion change of the file.
- For a red test it is `redtest.loosened`, which refuses the change, also when the doubts name the file. Any other setup or
  compile fix of a red test file (a missing `using`, a changed preparation) stays allowed when the doubts name the file.
- The finding takes no other one away. A file in which nothing else was found still has to be named by the implementer
  (`existingtest.unreported`), and in the gate that stays a warning.
- A renamed test is compared by its assertions, as a gone test and a new one.
- C#, Java and scripts are read by brackets and words, Python by indentation (also `raise` and `except`), on
  the text without comments and strings that the reading of the assertions gives.

### What does not count

New test methods, helper methods, code after the last assertion, a `return` that ends only a lambda or a local function, an
`if`, `#if` or `try` that ends before the assertion and holds no `return` or `throw` that can leave the test, and
`x ?? throw ...`.

### Limits

The guard reads the statements named above inside the test methods it recognises. Loops and other control flow, code moved out
of the test method, helpers, input data, and configuration outside the test body are not judged by this rule. The review of the
change stays the check for them. In a file with an extreme nesting depth, the rest of the file counts as one statement.

## Consequences

Good: a person sees which assertions the added code can switch off, and what that code is.

Bad: a task that makes a test depend on a condition, or edits such a condition, is held although it may be right. A `throw`
is held too, although it mostly makes the test fail. A test file is read once more in each reading.

## Alternatives considered

- Hold every change of an existing test file that adds one of these words: a helper, a lambda or a new test would be held.
- Refuse every change of a red test file, whatever the doubts say: it would remove the allowed fix of a compile error or of a
  wrong setup, which the implementer prompt describes.
- One record per test instead of one per assertion: an approval would then also cover the same code moved further up.
