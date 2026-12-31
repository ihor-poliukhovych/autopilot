# 0336. Python tests in a .NET project hold the change for a person

## Status

accepted

## Date

2026-12-30

## Context

ADR 0191 rejects a .NET change whose changed test files declare no test class. ADR 0264 excepts web code. A change to a Python
tool of a .NET repository, with normal pytest functions, was still rejected with "the changed test files declare no test
class", and no agent could satisfy the rule. The gate runs only `dotnet test`, so it cannot prove such a change either.

## Decision

This amends ADR 0191 and ADR 0264. When the test command is `dotnet test` and every file under `gate.testPaths` that gained a
line is web code or Python (`.py`), the base run is unknown instead of empty, so the change is not rejected for it. When at
least one of these files is Python, the gate adds the warning `evidence.tests-not-run`, which names the files and says that
they were not run.

The warning holds the change like `security.answered-hold` (ADR 0307): it is published as a draft, the pool parks the task with
`NeedsPersonReview`, no retry is used, and the publisher does not turn auto-merge on. `OtherLanguageTests` is the one place
that knows these languages; the facts and the gate both ask it.

A .NET helper, a data file, a snapshot or a project file without a test class is still rejected, also next to a Python test.
Web tests alone keep the plain warning of ADR 0264.

## Consequences

Good: a task about a Python tool can end in a pull request, and nothing about it passes silently.

Bad: a person must run or read the Python tests. A .NET source change whose only added test lines are in a `.py` file was
rejected before and is now held for a person.

## Alternatives considered

- Only the warning, without a hold: the change could be auto-merged although nothing ran its tests.
- Hold web tests alone too: it would change ADR 0264 for projects that merge such changes today.
- Run pytest on the base: the gate has no setting for a second test command.
- Keep the rejection: every such task fails after its retries, and a person does the whole work.
