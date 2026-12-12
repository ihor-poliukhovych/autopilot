# 0162. The gate says when the base is red, and names the test assemblies it skips

## Status

accepted

## Date

2026-12-12

## Context

Task 1002. The base commit that the gate compares against failed 23 tests in the gate's clean checkout, and the gate
treated that as normal: the branch and the base failed the same tests, so nothing was rejected, and nobody was told that
a regression in those tests could not show. A full gate run also costs 40 to 50 minutes, most of it the Cli test assembly.

`gate.scope: affected` (ADR 0071, ADR 0108) already runs only the test projects that the changed files reach by project
reference, falls back to the full suite for a shared or unowned file, and keeps the full run for the post-merge check.
It is off by default. Its log line named the projects that ran, not the ones it left out or why.

## Decision

- **A red base is a warning, not a finding.** When the base's own test run has failed tests, `TestFacts.BaseRed` holds the
  base commit, the count and the names. `MergeGate` adds a warning with the rule id `baseRed` ("The base is red: N tests
  (names)..."). It is in `gate.json` (`warnings`, and `baseRed` with commit, count and names), in the gate log
  (`== gate-base (<commit>): the base is red: N tests` and the `gate warning [baseRed]` line), in the facts table of
  `REJECTED.md` and of the draft (`Base commit | the base is red: N tests`). The comparison of the branch with the base
  does not change: a test that fails on both is still only the existing `tests.base-failing` warning.
- **One Inbox item per base commit.** The pipeline tells the pool's workspace after each gate run (`OnBaseRed`):
  `BaseRedStore` (`base-red.json` in the project folder) keeps one entry per commit, however many tasks were gated on it,
  and the Inbox shows it as a `base-red` item that a person can dismiss. A gate that finds a green base clears the entries.
- **The reach rule stays `gate.scope: affected`; no second setting.** A test project runs when it references a changed
  project, directly or through other projects, or is named after it (`Foo` and `Foo.Tests`). A shared file (`*.props`,
  `*.targets`, `Directory.*`, solution files) or a file in no project runs all. The gate log now adds which test
  assemblies were skipped and why: "skipped N: <projects>: no project reference leads from them to <changed projects>".
  The full run stays for the post-merge check and the pool's final check. `full` stays the default of the setting
  (ADR 0005: the setting in `.autopilot/autopilot.json` is a person's change).

## Consequences

Good: a red base is seen once, with its names, and a person can fix it; a gate log shows what a reduced run left out.

Bad: in this repository `Autopilot.Cli` references `Web`, `Core`, `ClaudeCode`, `Diagnostics` and `AzureDevOps`, so the
Cli and Diagnostics tests are reached by a change in any of them. The reach rule saves the Cli assembly only for changes
that no source project the Cli references touches (test files, the Cli's own tests of other projects), not for a
`src/Autopilot.Web/**` change. A red base seen only in an affected run covers only the test projects of that run.

## Alternatives considered

- A new setting `gate.testReach`: it would mean the same as `gate.scope: affected`; two settings for one rule would
  disagree.
- Treat a red base as a finding: it would reject every change until the base is fixed, and the failures are not the
  change's (ADR 0130).
- One Inbox item per task: the same commit would show once for every task gated on it.
