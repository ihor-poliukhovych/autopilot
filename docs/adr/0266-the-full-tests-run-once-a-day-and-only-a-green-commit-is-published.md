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
- Every run of main or of a tag that neither published a version nor had nothing new to publish is reported, in three
  kinds. Each has its own title and marker label, so one kind is never taken for another:
  - a test job failed: "Nightly tests are red on main", `tests-red`, with the failing tests of each system (macOS now
    counts);
  - a job was cancelled or ran over its time limit (also no runner, or a test or release job that never ran):
    "A daily release job was cancelled or timed out", `release-cancelled`;
  - the tests passed and the publish job failed: "The daily release failed to publish", `publish-failed`, with the failed
    step.
  Every such issue also has `bug` (the intake skips an issue without a configured label) and `urgent`.
- While an issue of that kind is open, the next run with the same result comments on it. It closes the issue and opens a
  new one instead when a fix was tried: a pull request of this repository references the issue (GitHub's cross-reference
  or a manual link), was merged after the issue was opened, and the tested commit holds its merge commit. A fix merged
  while the run was already testing an older commit is therefore not counted against it. The intake makes no new task
  for an issue that has one, so without the new issue a second red day would bring no work.
- A later run on main closes the open issue: `tests-red` when all three test jobs passed, `release-cancelled` when the
  tests and the release job passed, `publish-failed` when a version was really published (a tag run too). "Nothing new to
  publish" does not close `publish-failed`: a failed tag run leaves its tag, and main then has nothing new.
- A run on another branch reports nothing. The logic is `.github/ci/report-release.js`; `ReleaseReportTests` run it with
  a fake `gh`.
- `[skip release]` is dropped: with one release for all commits of a day, one commit message cannot keep its change out.
- The test jobs moved from `build.yml` to `release.yml`, because NuGet.org trusts that file name and the push must follow
  the tests in the same run. The test jobs can only read the repository; only the release job gets `contents: write` and
  `id-token: write`, and only the report job gets `issues: write`, with read access to the run and to pull requests.

The rules of ADR 0205 on which number goes up, and on databases and settings of older releases, stay.

## Consequences

Good: every package on NuGet.org passed the full suite on all three systems; fewer versions; a push to main costs less.

Bad: an error that only the full run finds can stay on main for up to a day, and the day's package waits until it is
fixed, so a fix on main can take a day or more to reach the installed tool. A red or flaky test on any one system, macOS
included, holds the release back. A run that a person cancels on main is reported too. A pull request that only mentions
an open issue and is merged counts as a tried fix, so the next bad run replaces the issue. A fix that reaches main without
a pull request that references the issue (for example through a squashed integration branch) is not seen: the run keeps
commenting until a good run closes the issue. A failure of the report job itself is seen only on the Actions tab. The new
workflow cannot be tried by a pull request: its first real publishing run is the first run on main after the merge.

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
