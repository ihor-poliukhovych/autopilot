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
method with the base. Rows of a method are equal when they are equal without comments and without whitespace outside strings;
only the rows missing from the new version are looked at.

- A row that is gone while the method gained another row is a changed row: finding `existingtest.loosened`, approvable, with an
  `AssertionChange` that holds the test method, the old row and the new row. Rows are paired in order.
- A row that is gone while the method gained none is a removed row: finding `existingtest.removed`, approvable, with an
  `AssertionChange` whose new text is empty, like a removed assertion (the file then needs a person's approval, as in ADR 0285).
- An added row, rows that only changed order, and rows that only changed whitespace, line layout or comments are not held.
- Rows are read from `[InlineData]`, `[TestCase]` and `[DataRow]` (also inside a list such as `[Theory, InlineData(1)]`, with or
  without a namespace or the `Attribute` suffix) and from the array that is the first argument of `test.each`, and `it.each` in
  script files. A row belongs to the method that follows the attribute (C#) or to the test
  call (script). A row in a string or comment is not a row.
- A file whose only change is such a row is no longer reported as `existingtest.unreported`: it gets the held finding instead.

### The kinds of rows differ in one point

The rule only adds findings. A `[TestCase(...)]` line is also a test marker of the existing rule that counts test methods, so
a removed `[TestCase]` row lowers that count and is rejected today with a finding that cannot be approved. That stays: the
row rule adds its own approvable finding beside it, and the rejection still stands, so a removed `[TestCase]` row does not
become a change that a person can approve. `[InlineData]`, `[DataRow]` and `test.each` rows are no test markers, so a removed
one is new to the gate and is held for approval like a removed assertion. No other finding of today becomes easier to approve.

### Limits

- Python (`pytest.mark.parametrize`), the tagged-template table of `test.each\`...\``, `describe.each`, and a row table that a
  variable or another function builds are not read.
- `[MemberData]`, `[ClassData]`, `[TestCaseSource]` and `[DynamicData]` rows live elsewhere and are not read.
- A test that is gone altogether is reported by its marker and its assertions as before, not by its rows.
- A row is compared as text: `1.0` and `1` differ, and a constant renamed in a row is a changed row.

## Consequences

Good: a changed expected value in a row is seen, with the test and both rows named.

Bad: a task that only reworks the rows of a table test is held for a person where it used to pass.

## Alternatives considered

- Make a removed `[TestCase]` row approvable like the other kinds: it would make a rejected change approvable.
- Count rows as assertions in the existing reading: they are no statements of a method body, so the pairing per test would break.
