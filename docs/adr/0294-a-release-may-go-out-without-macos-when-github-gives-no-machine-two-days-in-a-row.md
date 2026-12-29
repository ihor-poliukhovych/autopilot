# 0294. A release may go out without macOS when GitHub gives no machine two days in a row

## Status

superseded by 0319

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
  for the machine; and the scheduled run created on the day before (UTC) exists, is finished, and every attempt of its macOS
  job ended for the machine. Only scheduled runs of main count as the two days: a manual run or a run of a tag is never one
  of them. A rerun keeps the creation day of its run, so it is no second day either. A day with no scheduled run breaks the
  row.
- Red macOS tests stay in the way. The gate reads the newest 100 runs of the workflow, keeps those of this repository on
  main or on a version tag (runs of forks and other branches count for nothing), and goes from the newest one back. A red
  macOS result, also a failed step of a job that is still going, means no. The answer is yes only when it reaches a macOS
  pass on main first. A pass of a tag run does not count, because a tag may sit on an older commit. No pass in the list
  means no.
- The job `release-without-macos` runs the steps of the `release` job (a YAML anchor, one copy), with the same
  permissions, and only in the first attempt of a run: running it again would reuse the gate's old answer. The `release`
  job keeps its conditions and still needs every test job green. Its shared step "GitHub release" changes: the title is a
  variable and the step has `RUN_URL`, so that the release without macOS can say so.
- The gate reads runs, jobs and job annotations: `contents`, `actions` and `checks`, all read only. It adds no write
  permission, secret or third-party action.
- The report puts a lost runner under `release-cancelled`, not `tests-red`, by the shape of the job alone, and names for
  each stopped job whether it was cancelled before it ran on a runner or lost it. The report job cannot tell a queued job
  that a person cancelled from one without a machine, so it claims neither. It names the release without macOS only in the
  first attempt of a scheduled run of main. The issue titles and labels do not change.

## Consequences

Good: a few days without macOS machines no longer stop every release; a lost runner no longer looks like a broken test.

Bad: a version can reach users without any macOS test. Two days pass before that. A rerun never publishes without macOS,
so a failed publish waits for the next scheduled run. When the newest 100 runs hold no macOS pass on main, nothing is
published without macOS until a run passes there. A test that starves the runner until it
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
