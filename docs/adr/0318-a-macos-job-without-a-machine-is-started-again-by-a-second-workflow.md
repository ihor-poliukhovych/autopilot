# 0318. A macOS job without a machine is started again by a second workflow

## Status

superseded by 0319

## Date

2026-12-29

## Context

ADR 0294 lets a release go out without macOS after two days without a machine, but nothing started the macOS job again,
so one missing machine still cost a day (issue 1009). Starting a job needs the permission `actions: write`. The owner
decided that one job may have it: the one that restarts. GitHub can start a job again only after the whole run is over,
and jobs that need it run again with it.

## Decision

- A workflow `restart-macos.yml` runs when a run of `Release` on main is completed. Its one job has `contents: read`,
  `checks: read` and `actions: write`; no other job of the repository gets a new permission. It makes a sparse checkout
  of the default branch (`.github/ci` and the files at the repository root) and runs `restart-macos.js`.
- The script starts the macOS job again only when all of this holds: the run is a scheduled run of the default branch of
  this repository, of `release.yml`, it ended as `failure` (a run that a person cancelled ends as `cancelled`), and it is
  the newest scheduled run; the Windows and Ubuntu jobs of every attempt are green; every attempt of the macOS job ended
  for a missing or lost machine, told as in ADR 0294 by the shape of the job and its failure annotation; and both publish
  jobs are listed and were skipped. Anything else, anything unknown and any error of the API mean no restart.
- At most 2 restarts: the run must be in attempt 1 or 2. The number is GitHub's `run_attempt`, so no state is kept and
  nothing that fails can reset it. A rerun by a person uses up the limit too. The condition stands in the workflow as well
  as in the script.
- The wait has its own limit: no restart starts 6 hours or more after the run was created.
- The script starts one job (`jobs/{id}/rerun`), so green jobs are not run again, and the jobs that need it run again:
  the report, the release and the gate. ADR 0294 stays as it is: only the first attempt publishes without macOS, a rerun is
  no second day, and every attempt of a day must be without a machine for that day to count.
- The report names how many attempts the workflow started (those whose triggering actor is `github-actions[bot]`). It
  still opens or comments the `release-cancelled` issue in each attempt, and a later attempt that releases closes it.

## Consequences

Good: a missing or lost machine usually costs minutes instead of a day, and Windows and Ubuntu are not run again.

Bad: when the restarts help, an issue was opened and closed for nothing. When the gate already published without macOS in
the first attempt, nothing is restarted, so that version stays untested on macOS. A single attempt still waits for a
machine as long as GitHub lets it (about 15 minutes in the cases seen): GitHub cancels only a whole run, and cancelling it
would also cancel the Windows and Ubuntu jobs and look like a cancel by a person. A failed restart call leaves a red run of
`Restart macOS` and the issue open. The rule depends on the wording of two GitHub annotations and on a run without a
machine ending as `failure`. A rerun started with the token of a workflow is not a documented trigger of `workflow_run`,
though public repositories show that it is one; if it stops being one, there is only one restart.

## Alternatives considered

- A job in `release.yml`: GitHub does not start a job again while its run is going on.
- Cancel a waiting job after an own time: there is no call to cancel one job.
- `rerun-failed-jobs`: it would choose the jobs itself; starting the one job says exactly what runs.
- A counter in an artifact or a variable: more permissions and more that can fail than `run_attempt`.
