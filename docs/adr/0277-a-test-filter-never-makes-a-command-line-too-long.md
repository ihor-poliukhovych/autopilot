# 0277. A test filter never makes a command line too long

## Status

accepted

## Date

2026-12-26

## Context

Issue 973. `cmd.exe` takes at most 8191 characters and does not start a longer line. ADR 0267 limited the class filter only
when a web file changed. A change of many C# files, the base run of its new tests and a rerun of many failed tests built
lines that did not start, and the gate read this as failed tests.

## Decision

- The class filter limit of 7000 characters applies to every changed file, not only to web files. Over it the test project
  runs without the filter.
- A filter whose whole command (project, configured options, other filter parts) would pass 7791 characters is left off the
  same way. The log says why. The rest is kept for the TRX logger and results folder.
- The base run of new and changed test classes uses several commands when one is too long. Each class is in exactly one and
  the results are read together.
- No rerun command is made for failed names that do not fit; the failures stand, or the full base suite runs.
- When the shell refuses a line, the message names that instead of failed tests.
- The limits are the same on every system, so plans and cached base results do not differ between systems.

## Consequences

- A large change runs more tests than its covering classes, never fewer.
- A configured command that is too long by itself still fails; the message says so.
- The refusal is recognised by the English text of `cmd.exe`.

## Alternatives considered

- Split the class filter of a project into several runs: more code in the gate, the slices and the counts, for a case where
  most of the project's tests run anyway.
