# 0294. A release may go out without macOS when GitHub gives no machine two days in a row

## Status

accepted

## Date

2026-12-28

## Context

ADR 0266 publishes only when the test jobs of Windows, Ubuntu and macOS are green. On 2026-12-27 the macOS runner was
lost in the middle of the tests, and on 2026-12-28 GitHub gave the macOS job no machine in two attempts. No test had
failed, and nothing could be published. GitHub reports a lost runner as `failure`, so the first case was also reported as
red tests (issue 1009). The owner decided that a release may then go out, and must say so.

## Decision

- This changes one rule of ADR 0266. Windows and Ubuntu must be green, always. macOS must be green, except when GitHub
  gave its job no machine, or lost it, in the scheduled runs of two days in a row on main. The release then says "not
  tested on macOS" in its title and in its notes. When macOS tests ran and failed, nothing is published.
- A missing machine is: the job is `cancelled`, has no runner and no step, and its only failure annotation says that it
  was not acquired by a runner. A lost machine is: the job is `failure`, no step failed, the `Test` step has no conclusion,
  and its only failure annotation says that the runner lost communication. Anything else, anything unknown and any error
  of the API count as before, and nothing is published. A job over its time limit is not a machine problem.
- The job `macos-gate` decides, with `.github/ci/macos-gate.js`. It says yes only when all of this holds: the run is a
  scheduled run of main and the newest scheduled run; Windows and Ubuntu are green; every attempt of its macOS job ended
  for the machine; the scheduled run created on the day before (UTC) exists, is finished, and every attempt of its macOS job
  ended for the machine; and the newest macOS result of the release runs on main is not red. A manual run is never one of
  the two days. A rerun keeps the creation day of its run, so it is no second day either. A day with no scheduled run
  breaks the row.
- The job `release-without-macos` runs the steps of the `release` job (a YAML anchor, one copy), with the same
  permissions. The `release` job is unchanged and still needs every test job green.
- The gate reads runs, jobs and job annotations: `contents`, `actions` and `checks`, all read only. It adds no write
  permission, secret or third-party action.
- The report puts a lost runner under `release-cancelled`, not `tests-red`, by the shape of the job alone, and names for
  each stopped job whether it never got a runner or lost it. The issue titles and labels do not change.

## Consequences

Good: a week without macOS machines no longer stops every release; a lost runner no longer looks like a broken test.

Bad: a version can reach users without any macOS test. Two days pass before that. A test that starves the runner until it
is lost looks like a lost machine; GitHub's annotation says so itself, and after two days such a version goes out. The
rule depends on the wording of two GitHub annotations: when GitHub changes it, nothing is published without macOS until
the script follows. The report job runs before the publish of `release-without-macos` ends, so a failure of that publish
opens no `publish-failed` issue; the `release-cancelled` issue of the run stays open, and the failure is on the Actions
tab. The NuGet.org package itself does not say that macOS was not tested; the GitHub release does. The gate and the
second publish job can only be seen working in a real scheduled run.

Not done: a test job without a runner is not started again by itself. Restarting a job needs `actions: write`, which no
job of the workflow has. There is also no own limit on how long a job waits for a machine: `timeout-minutes` counts only
the time on a machine, and cancelling a waiting job needs the same permission. GitHub's limit ends the wait.

## Alternatives considered

- Restart the macOS job from the workflow: needs `actions: write`.
- Let the `release` job run after a failed test job with a condition: one mistake in the condition would publish after red
  tests, and the job would no longer need every test green.
- Keep a record of the day before in an artifact or a variable: a variable needs a write permission, and the runs, jobs and
  annotations already say what happened.
