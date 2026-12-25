# 0264. A web-only test change is not a .NET test change without a class

## Status

accepted

## Date

2026-12-25

## Context

ADR 0191 rejects a .NET change whose changed test files declare no test class. A change to the web part of a repository that
adds only `*.test.tsx` files listed in `gate.testPaths` has no .NET test class either, so it was always rejected, although
the .NET test command does not judge those files (GitHub issue 895).

## Decision

This amends ADR 0191. When no changed test file declares a test class, a .NET change has an empty list (rejected) if at least
one file under `gate.testPaths` that gained a line is not web code. If every such file is web code (`.ts`, `.tsx`, `.js`,
`.jsx`, `.mjs`, `.cjs`, `.mts`, `.cts`), the result is unknown: the gate keeps the added-line check and warns. The rest of
ADR 0191 holds, so a data file, a snapshot, a `.csproj`, an `.fs` or a `.vb` file is still rejected.

## Consequences

Good: a task that changes only the web part and adds web tests can pass the gate.

Bad: for such a change nothing proves that the web tests fail on the base. This also holds for a .NET source change whose only
added test lines are in web code files; the warning is what the person sees.

## Alternatives considered

- Judge only `.cs` files: it also lets through a source change whose only added test lines are in a data file, a project
  file, a snapshot or another .NET language, which were rejected before.
- Run the web tests on the base with the web stack's own command: the gate has no setting for a second test command.
