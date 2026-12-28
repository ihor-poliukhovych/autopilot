# 0303. Moq and NSubstitute checks and helpers of other files count as assertions

## Status

accepted

## Date

2026-12-29

## Context

`RedTestGuard` finds the assertions of an existing test with one pattern and, since ADR 0285, follows helpers of the same file.
A Moq check (`mock.Verify(x => x.Send(2), Times.Once)`, `VerifyAll()`, `VerifyNoOtherCalls()`) and an NSubstitute check
(`sub.Received(1).Send(2)`) were not found, and neither was an assertion inside a helper that another file declares (a base
class). A change or removal of them passed unseen (issue 1016). Two shapes of string were also read wrongly (review of
issue 1006): a hole that spans lines in a plain interpolated string, and a literal `{` in a `$$"""` string.

## Decision

- These count as assertions: `.VerifyAll(`, `.VerifyNoOtherCalls(`, `.VerifySet(`, `.VerifyGet(`, `.Received(`,
  `.DidNotReceive(` (with `WithAnyArgs`), `Received.InOrder(`, and `.Verify(` when its first argument is a lambda
  (`x => ...`, `(x) => ...`) or the bracket ends the line. A changed or removed one is held for a person like any assertion.
- A production method named `Verify` is kept apart by that lambda rule: `service.Verify(token)` has no lambda, so a test that
  calls it as its action does not get an assertion finding. Limits: a production `Verify` that takes a lambda, or a call
  that starts on a line of its own (`Verify(` at the end of the line), reads as a mock check. That is held when changed,
  never rejected, so the cost is a question to a person, not a stopped task. A mock `Verify` whose first argument is a
  variable holding an expression is not seen.
- A call of a helper that another C# file of the same test project declares is followed like a helper of the same file.
  The project is the nearest folder above the file with a `.csproj`; its `.cs` files outside `bin` and `obj` are read from
  the worktree, a helper that asserts through another helper counts (two passes), and a method a file declares itself
  with the same name that does not assert is not replaced. Limits: C# only, helpers are known by name, not by type or
  overload, and a helper outside the project (another project, a package) is not seen.
- A hole of an interpolated string may span lines; the string stays open until the hole closes. In a string with `n` dollar
  signs a hole opens with `n` braces, so a single `{` in `$$"""..."""` is text.

## Consequences

Good: a changed Moq or NSubstitute check and a changed argument of a base-class helper are held, with the changed line listed.

Bad: more changes are held for a person, among them an edited production `Verify` call that has a lambda, and a name shared
by an asserting helper in one file and an unrelated method in another.

## Alternatives considered

- Count every `.Verify(` call: an ordinary task that calls a production `Verify` would be held whenever it touched that line.
- Only name the cross-file limit in the docs: a base-class helper is common, and a person would not see its changed literal.
