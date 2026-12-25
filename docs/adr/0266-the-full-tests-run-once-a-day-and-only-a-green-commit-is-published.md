# 0266. The full tests run once a day, and only a green commit is published

## Status

accepted

## Date

2026-12-25

## Context

ADR 0205 published a patch version on every push to main after the fast tests. The end-to-end classes ran only in a
separate nightly run (ADR 0164), whose result did not hold anything back: a commit that failed the full suite, or failed
only on Windows or macOS, was already on NuGet.org, and `autopilot update` installed it. Running the full suite for every
task or every pull request is too slow (about 50 minutes on a Windows runner). The owner wants fewer tests per task, the
full tests and the package once a day, and a task of high priority when they fail.

## Decision

- Pull requests and pushes to main are checked as before (ADR 0164): build on Windows and Ubuntu, fast tests on Ubuntu,
  the same required check names. A push to main publishes nothing.
- `release.yml` runs once a day on main: the full test suite on Windows, Ubuntu and macOS. Only when all three jobs are
  green, the same commit is packed, checked, pushed to NuGet.org with the next patch version and released on GitHub.
  Nothing is published when a tag is already on that commit or on a later one.
- The same run starts by hand ("Run workflow" on main or on a version tag) and on a pushed tag `vMAJOR.MINOR.PATCH`,
  which still releases exactly that version and must be on main. A run by hand on another branch only tests.
- A red run of main or of a tag publishes nothing and opens or updates the `tests-red` issue, labelled `bug` (the intake
  skips an issue without a configured label) and `urgent`, with the failing tests of each system. macOS now counts.
- `[skip release]` is dropped: with one release for all commits of a day, one commit message cannot keep its change out.
- The test jobs moved from `build.yml` to `release.yml`, because NuGet.org trusts that file name and the push must follow
  the tests in the same run. The test jobs can only read the repository; only the release job gets `contents: write` and
  `id-token: write`, and only the report job gets `issues: write`.

The rules of ADR 0205 on which number goes up, and on databases and settings of older releases, stay.

## Consequences

Good: every package on NuGet.org passed the full suite on all three systems; fewer versions; a push to main costs less.

Bad: an error that only the full run finds can stay on main for up to a day, and the day's package waits until it is
fixed, so a fix on main can take a day or more to reach the installed tool. A red or flaky test on any one system, macOS
included, holds the release back. A job that GitHub cancels (no runner, time limit) publishes nothing and opens no issue,
and a failed push to NuGet.org opens none either; both are seen only on the Actions tab. The new workflow cannot be tried
by a pull request: its first real publishing run is the first run on main after the merge.

A narrower task gate changes nothing here: what the gate runs is a project setting. ADR 0236 asks a project with
`gate.scope` `ci` to run the full suite on every pull request, and this repository's pull requests do not. A test that a
narrow gate leaves out is run by the fast tests of the pull request or, for the end-to-end classes and for Windows and
macOS, by the daily run.

## Alternatives considered

- Run the full or the Windows tests on every pull request: every task would wait 30 to 50 minutes.
- Collect tasks on the integration branch and test each batch: a failure has to be traced to one task of the batch, and
  the pool's flow would have to change.
- Keep a release per push and only report the nightly run: broken packages keep reaching users.
- A second workflow file for the tests, started before `release.yml`: the publishing run could then take another commit
  than the tested one.
