# 0038. Several build and test commands as one chained line

## Status

proposed

## Date

2026-12-02

## Context

Task 9 asked to support Python and JavaScript projects and repositories with a backend and a frontend, which need
more than one build and one test command. The config has one string each, `commands.build` and `commands.test`,
and existing `autopilot.json` files must stay valid. Build and test lines run through `ShellRunner`: `cmd.exe /d /s /c`
on Windows and `/bin/sh -c` elsewhere. Both support `&&`; Windows PowerShell 5.1 does not, so the line must never be
handed to it.

## Decision

Keep `commands.build` and `commands.test` as single strings. A repository with several parts chains them with `&&`
in that one string, for example `cd backend && dotnet test && cd ../frontend && npm test`. The config format does not
change. (Answer of the pool master to task 9, option 2.)

## Consequences

Good: no config migration, old configs stay valid, and a list can replace the string later without breaking them.
The first failing part stops the line, so the gate sees a failure.

Bad: a test line that does not start with `dotnet test` loses the harness TRX: no affected tests, no one more run of
failed tests, no re-run of named tests for park evidence, and the .NET part is counted only if it writes its own
report (see `docs/knowledge/testing/test-counts-from-reports.md`). The line depends on the shell `ShellRunner` uses;
changing it to PowerShell 5.1 would break every chained command. The implementer may run the configured line as a
whole, but each part on its own needs its own `allowedCommands` entry. `StackDetector.Commands` chains the commands of
every detected stack with `&&` into one build and one test line, and `autopilot init` uses that analysis
(`ProjectProposal.DetectAsync` and `AnalysisApplier.ToConfig`), so it proposes the chained line itself. Each part names
its own folder (a path, `--prefix`, `-C`, ...) instead of `cd`, so the line runs from the project root. A root
`package.json` whose scripts already run the other stacks still leads alone and is not chained a second time.
A chained line that starts with `dotnet test` is not a harness `dotnet test` command either
(`TrxTestCounts.IsPlainDotnetTest`): the gate adds no TRX options to it, since they would reach the last part, and
treats it like any other non-dotnet line (no affected tests, no rerun of failed tests, counts from report files).

## Alternatives considered

- **A list of build and test commands in the config.** Rejected for now: it changes the config format and every reader
  of `commands.*`. It can still come later.
- **One command per detected stack, run by the gate in turn.** Not chosen: same format change, and the gate's
  counting and affected-test logic would need to handle several commands.
