# 0313. A changed or removed row of a table test is held

## Status

accepted

## Date

2026-12-29

## Context

ADR 0203 holds a changed assertion of an existing test for a person, and ADR 0285 does the same for a removed one. The expected
values of a table test often stand in its rows, not in an assertion: `[InlineData(2, 3, 5)]`, `[TestCase(...)]`,
`[DataRow(...)]`, or a row of `test.each`. A changed value in a row, and a removed row, were not held (issue 1064; ADR 0303
named this as not covered).

## Decision

`RedTestGuard` reads the rows of each test method of the changed file, besides the readings of ADR 0303, and compares them per
method with the base. Rows of a method are equal when they are equal without comments, without whitespace outside strings and
without a trailing comma before a closing bracket; the namespace and the `Attribute` suffix of a row attribute do not count.
Only the rows missing from the new version are looked at.

- A row that is gone while the method gained another row is a changed row: finding `existingtest.loosened`, approvable, with an
  `AssertionChange` that holds the test method, the old row and the new row. Rows are paired in order.
- A row that is gone while the method gained none is a removed row: finding `existingtest.removed`, approvable, with an
  `AssertionChange` whose new text is empty, like a removed assertion (the file then needs a person's approval, as in ADR 0285).
- An added row, rows that only changed order, and rows that only changed whitespace, line layout or comments are not held.
- A test that was renamed, itself or its class or suite, is a gone method and a new one. When the file has a new method, each
  row of the gone methods has to stand in a new method, or be one that another method gained; else it is held as changed or
  removed, under the name of the gone test.
- Rows are read from `[InlineData]`, `[TestCase]` and `[DataRow]` in an attribute list before a member (also in a list such as
  `[Theory, InlineData(1)]`, with a namespace, the `Attribute` suffix or type arguments), and from the array that is the first
  argument of a call `test.each(...)` or `it.each(...)`, also with a modifier (`test.only.each`) or a type argument on the
  line of the call. A row belongs to the method that follows the attribute (C#) or to the test call that starts the line
  (script). A row in a string or comment is not a row.
- A row finding replaces `existingtest.unreported` (`redtest.unreported` for a red test file) only when the file equals its base
  once the rows of its test methods are taken out, layout aside. With any other change, also in a comment outside a row, the
  warning is given or left out as it would be without the row finding.

### The kinds of rows differ in one point

The rows take no finding and no listed change of the other readings away; the only thing they replace is the warning above.
A `[TestCase(...)]` line is also a test marker of the existing rule that counts test methods, so a removed `[TestCase]` row
lowers that count and is rejected today with a finding that cannot be approved. That stays: the row rule adds its own
approvable finding beside it, and the rejection still stands, so a removed `[TestCase]` row does not become a change that a
person can approve. `[InlineData]`, `[DataRow]` and `test.each` rows are no test markers, so a removed one is new to the gate
and is held for approval like a removed assertion. No other finding of today becomes easier to approve.

### Limits

- Python (`pytest.mark.parametrize`), the tagged-template table of `test.each\`...\``, `describe.each`, `xit.each` and
  `fit.each`, a type argument over several lines, and a row table that a variable or another function builds are not read.
- `[MemberData]`, `[ClassData]`, `[TestCaseSource]` and `[DynamicData]` rows live elsewhere and are not read.
- `#if` around a row is not evaluated: the row still counts as there. It is a change of the file, so it is named by
  `existingtest.unreported` as before.
- A row attribute under an alias (`using Data = Xunit.InlineDataAttribute;`) is not read.
- When a test is gone and the file has no new method, its rows are not compared: it is reported by its marker and its
  assertions as before.
- A row is compared as text: `1.0` and `1` differ, and a constant renamed in a row is a changed row.
- Strings and comments are told apart by the reading of the assertions, not by a parser: `//` in the text of a JSX element
  counts as a comment, and so does `//` in a regular expression right after `=>` or `return`. Rows after such text can stay
  unread.

## Consequences

Good: a changed expected value in a row is seen, with the test and both rows named.

Bad: a task that only reworks the rows of a table test is held for a person where it used to pass.

## Alternatives considered

- Make a removed `[TestCase]` row approvable like the other kinds: it would make a rejected change approvable.
- Count rows as assertions in the existing reading: they are no statements of a method body, so the pairing per test would break.
