# 0108. Affected checks build changed projects the build misses and say when no test covers a change

## Status

accepted

## Date

2026-12-08

## Context

With `gate.scope: affected` (ADR 0071) the test step follows the changed files, but the build is always the configured
`commands.build`, and when no test project references a changed project the plan falls back to the configured test command.
A project whose commands name only part of a large solution could therefore get slices reported as "committed, build and
tests pass" for code that was never compiled or tested (issue 312).

## Decision

- With scope `affected`, the checks after a slice and the gate's branch run build each changed project that the configured
  `dotnet build` does not cover (the projects of its solution or project argument and what they reference), one
  `dotnet build "<project>"` each, with the configured options. Another build command is left alone: nothing is guessed.
- Besides project references, a test project named `Foo.Tests`, `Foo.Test`, `Foo.UnitTests` or `Foo.IntegrationTests`
  is picked for a changed project `Foo`.
- A changed project that no test project covers (by reference or by name) is reported as "no test covers <project>":
  in the slice line (`committed, build passes; no test covers ...` instead of "build and tests pass"), in the gate log
  and as `noTestCovers` in gate.json. This does not fail the slice or the gate. When no test project covers any changed
  project the fallback to the configured test command stays.
- Scope `full` is unchanged.

## Consequences

Good: a green slice no longer claims checks that did not happen; uncompiled changed projects are built.

Bad: extra builds cost time in a large solution; the build coverage is read from the solution file text, so a
solution it cannot read adds no build.

## Alternatives considered

- Report only, build nothing extra: leaves code uncompiled.
- Fail the slice when nothing covers a change: rejects a common large-solution setup.
