# 0316. Holes of C# strings are read in one more reading, and the project scan skips files that are not regular

## Status

accepted

## Date

2026-12-29

## Context

`RedTestGuard` reads a test file in several readings and reports what any of them finds (ADR 0303). None of them knew a
comment or a raw string in a hole of an interpolated C# string, so a quote there could move where the outer string ends,
and a later statement was then read by its first line only. Reading these shapes inside the existing readings would not
be safe: a verbatim string with doubled quotes (`@"{""a"":""""}"`) looks like the start of a raw string to a reader that
does not treat the doubled quote as a quote, and a change of the reader can move the end of a statement the other way.

The search for helpers reads every `.cs` and `.csproj` file of a test project. A file that is a pipe is one of them by its
name, and opening it waits for a writer.

## Decision

- The readings of ADR 0303 read holes as before. One additional reading, of C# files only, reads in a hole a `//` or
  `/* */` comment (not inside a format clause), a raw string up to as many quotes as it starts with, and a doubled quote
  in a verbatim string as an escaped quote. A string whose prefix has `@` is never a raw string there, and a hole whose
  end is read this way is not turned into text because quotes stand before its end.
- That reading has the shapes and helpers of the readings with mock checks and, when there are any, of the helpers of
  other files. It runs only when it reads at least one line of the old or the new file differently.
- The project scan opens only files that report a size above zero. An empty file declares nothing, and a pipe or a device
  file reports no size.

## Consequences

Good: a later change after such a hole is held, and no finding of the earlier readings is lost, because the new reading
only adds to the union. A pipe in a test project does not stop the check.

Bad: more changes are held for a person where the new reading ends a statement later than the others. A file that needs the
reading is read once more. The reading is still not a parser: nested shapes it does not know are read as before. The
helpers of other files are parsed without it. A file that reports a size but never ends its reading is not covered.

## Alternatives considered

- Change how the existing readings read a hole: a statement that was read whole can then be cut short, and a change that
  was held would pass.
- A time limit for the project scan: past it the check would go on without helpers and pass what it held before.
