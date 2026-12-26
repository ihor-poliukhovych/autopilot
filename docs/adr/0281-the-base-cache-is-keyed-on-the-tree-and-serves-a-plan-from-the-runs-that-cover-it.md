# 0281. The base cache is keyed on the tree and serves a plan from the runs that cover it

## Status

accepted

## Date

2026-12-26

## Context

Task 1249. The gate cached the base result under a key that held the plan next to the tree, the commands and the tool version:
the picked projects of an affected run, their filters and the end-to-end marker (ADR 0165). A base tree that another gate had
tested was therefore built and tested again whenever the plan differed, also when every part of the new plan had already run.
In 24 hours 10 of 11 gates ran the base fresh, each for 14 to 41 minutes.

A wrong reuse is worse than a missed one: it compares the branch with a wrong base, sometimes without any sign of it. So the rule
of every decision here is: **when it is not certain that a stored run covers a part exactly, it does not cover it, and the tests
run.**

## Decision

- The cache file key is `SHA-256(gate-base/v5, tree, build command, test command, tool version)`, where the test command is the
  configured one, followed by `gate.testReport` when that says how results are read. The plan is no part of it any more; this
  replaces that rule of ADR 0165, the rest of ADR 0165 stands. Any change of a target, a runner or a flag, and another spelling
  of the same flag, is another key. The solution run and the per-project runs of the affected gate are both made from the one
  configured command, so they share an entry.
- An entry holds complete results, one per part that ran: a part is a test project (by its repo-relative path, or `*` for the
  whole command), the plan's filter and whether end-to-end classes ran. A run of the same part replaces the older result.
  Results are never added up. A part that did not finish (no counts, aborted, or failed without naming a failed test) is not
  stored.
- A plan is served only when every part of it is covered:
  - by a stored result of an equal part; or
  - for one test project, by a result of that project (or of the whole command) that had no filter of a plan and the same
    end-to-end setting. The tests of that project are picked from it. A filter is evaluated on the fully qualified name only, as
    the class and method that an xunit report gives, with `=`, `!=`, `~`, `!~`, `&`, `|` and parentheses, case ignored. A
    selection without any test covers nothing.
- A plan that runs the whole command is served only by a stored run of the whole command. Which test projects a solution runs is
  not read for certain from the files of a checkout, so it is never put together from project runs.
- The project of a test in a run of the whole command is the only project file in the nearest folder above its assembly that
  has one, when the names agree. Otherwise the test belongs to no project and that run does not cover one.
- A command whose only `--filter` is `Category!=E2E` leaves the end-to-end classes out of every run of it.
- When only some parts of an affected plan are covered, only the other projects run. If they give no complete result, the whole
  plan runs: a result of some parts is never the base of the plan.
- The entry is written to a temporary file and renamed. Two gates that write at once can lose the results of one of them.
- The log says which parts came from the cache: `== gate-base (<sha>): 6 of 6 projects from the cache (made ...)`, or `1 of 2
  projects from the cache ...; running the other 1: <project>`.
- Unchanged: a test command that picks its projects from the diff is never cached (ADR 0176, 0185); the same-base wait (D-035)
  shares one run; the head reuse needs a passing result of the same head commit; a run that stopped early or timed out is not
  stored.

## Consequences

Served: the same plan again; a project run for a later plan that filters that project by name, or asks for it among other
projects; a run of the whole command for later affected plans whose end-to-end setting is the same as the run's.

Not served, and tested again:

- An affected plan that leaves the end-to-end classes out, after a run that had them (a run of `dotnet test <solution>` without
  its own filter has them). xunit reports carry no categories, so those tests cannot be told apart. And the other way round.
- A plan of the whole command, after runs of projects.
- Any run that did not finish. That includes a command that fails without naming a failed test (a coverage threshold, a
  dead test host): such a base was cached before and is now tested every time.
- A filter on a category, a trait or anything but the fully qualified name, and any filtered run for another filter.
- A project filtered from a report of another framework than xunit, or from a report file of another kind.
- A project of a whole run whose assembly has another name than its project file, or is not built under the project's folder.

An entry grows with the test list, one line per test and part.

## Alternatives considered

- Keep the plan in the key and add a second index by tree: two places to keep in step.
- Store categories and pick the tests of a filter on them: the reports of this stack do not have them, so an absent category
  would be read as "none".
- List the test projects of a solution from the project files: conditions, imported properties and solution settings decide
  that, and only MSBuild knows them.
