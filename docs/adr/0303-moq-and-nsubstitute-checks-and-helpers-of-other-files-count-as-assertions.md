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

### What counts in addition

- In every C#, script or Python test file: `.VerifyAll(`, `.VerifyNoOtherCalls(`, `.VerifySet(`, `.VerifyGet(`,
  `.Received(`, `.DidNotReceive(` (with `WithAnyArgs`), `Received.InOrder(`, and `.Verify(` when its first argument is a
  lambda (`x => ...`, `(x) => ...`, `(ISender x) => ...`, `static x => ...`) or the bracket ends the line.
- Only in a C# file that uses Moq (a `using Moq` in the file, a `global using Moq` in a `.cs` file of its test project, or
  `<Using Include="Moq" />` in a `.csproj` of it): `.Verify()`, `Mock.Verify(`, `.Protected().Verify(`, and `.Verify(` with
  `Times.` on the same line.
- Helpers that another C# file of the same test project declares (a base class, a shared support class). The project is
  the nearest folder above the test file with a `.csproj`; its `.cs` files outside `bin`, `obj`, `node_modules` and `.git`
  are read from the worktree. No link (reparse point) is followed, so nothing outside the worktree is read, and a folder or
  file that cannot be read is left out. A project folder with more than 5000 such files and `.csproj` files gives no helpers
  and no global using. A call is followed by its plain name, or with a receiver that is `base` or the name of the class that declares
  the asserting helper (`Support.Check(a)`). A helper may assert through a helper of one further file. A call of another
  file's helper that stands inside a statement is read as part of that statement.
- A hole of a plain `$"..."` C# string may span lines, when all of it can be read for certain.
- With the additions, a `{` in a raw string with several `$` signs opens a hole only when it is repeated as many times as
  there are `$` signs.

### Additions never take a finding away

A file is judged in up to three readings, and what any of them finds is reported: (1) the assertion shapes and the helpers
of the same file, with a string that ends with its line; (2) the same with the mock checks and the holes over lines; (3)
the same with the helpers of other files. A removed assertion stays `removed` when another reading sees only a changed
one, and a line is listed once. A file in which the first reading finds nothing still has to be named by the implementer
(`existingtest.unreported`). The first reading reads strings as before, with one exception for all readings: in a raw
string with several `$` signs, a hole that does not end before the string's closing quotes on that line is text. So the
false finding behind a single `{` in a `$$"""` string (issue 1016) is gone: the compiler ends the string there too.

### Not covered

- Table rows: a changed or removed `[InlineData]` or `test.each` row is not held.
- A mock `Verify` that matches none of the shapes above: a variable holding an expression without `Times.`, a form without
  a lambda in a file that does not use Moq, `Times.` or `.Protected()` on another line than `.Verify(`, `VerifyAdd` and
  the like. A global using from outside the project folder (`Directory.Build.props`) is not seen.
- Helpers: C# only; no helper of another project or package; helpers are known by name, not by type or overload; not
  followed are a call through an instance or field (`_support.Check(a)`), a receiver with a namespace
  (`Tests.Support.Check(a)`), a subclass of the declaring class, an alias, and a chain of helpers through more than two other files.
- A hole over lines that holds a comment, a `/`, a format clause, an escape, or a verbatim, raw or interpolated string: the
  string is then read as ending with its line, as before, so a later value in that statement may be missed.
- A script template hole with a quote inside a regular expression literal is read correctly only by readings (2) and (3).

## Consequences

Good: a changed Moq or NSubstitute check and a changed argument of a shared helper are held, with the changed line listed.
A mistake in one of the additions cannot hide what was held before.

Bad: more changes are held for a person, among them an edited production `Verify` call that has a lambda (and in a file that
uses Moq, one without arguments), and a name shared by an asserting helper in one file and an unrelated method in another.
A changed test file is read up to three times and its project is read once per check, so the check takes about a second
for one file in a project of several hundred files, and several seconds when nearly all of them changed.

## Alternatives considered

- Count every `.Verify(` call: an ordinary task that calls a production `Verify` would be held whenever it touched that line.
- Only name the cross-file limit in the docs: a base-class helper is common, and a person would not see its changed literal.
- One reading with everything added: each addition can then move where a statement ends or pair a removed assertion with an
  added call, and so hide or soften what was reported before.
