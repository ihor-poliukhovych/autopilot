---
title: The gate does not build for a rejection it already knows
kind: rule
tags: [gate, review, fix-round, tests, budget, pool]
status: current
updated: 2026-12-07
sources: [762, 779, 817]
roles: [triage, implementer, reviewer]
---
# The gate does not build for a rejection it already knows

Task 762 (5-6 Dec 2026) built and tested for an hour three times although the reviewer had said RequestChanges on the
same commit. Four rules came out of it.

- **No approval, no build.** When the reviewer's verdict for the head is missing or not Approve, the gate rejects on
  the evidence and the diff alone. `gate-log.txt`, `REJECTED.md` and `gate.json` (`notBuiltOrTested`) say "not built or
  tested: the reviewer did not approve this head". Code: `KnownRejection`, `GateStep` in `AutopilotPipeline.Steps.cs`.
  An approved head runs as before.
- **A finding that stands goes to a person.** A round whose implementer lists the finding in `notFixed` while the
  reviewer still asks for changes ends the run: no second review, no gate, no new attempt. The task is parked with the
  code `FindingStands`; the re-check never puts it back. The stop reason in `review-rounds.json` is "finding still
  open after a fix round".
- **A fix round that commits nothing is rerun once (ADR 0239, replaces ADR 0052 decision 2 for this case).** The
  implementer runs again with the reviewer's finding quoted first and is asked for a reason in `notFixed`. The rerun
  takes one round of `FixRoundCap` and happens once per open finding. If it commits, the run goes on (review, gate). If
  it changes nothing and gives a reason, the task is parked as a question with `CannotFix`, and `REJECTED.md` and the
  park reason name the finding and the reason. With no reason it ends as `FindingStands`. Code:
  `RerunUnchangedFixAsync` in `AutopilotPipeline.FindingStands.cs`, switched on by `RerunUnchangedFix` (the CLI sets it).
- **Implementer: say what you did not fix.** Put each open finding or failing check in `notFixed`, with why. Do not
  report it as fixed. After a test fix round with `notFixed` the gate does not run again.
- **A cut-off test run is not a count drop.** The test command failed but its result files name no failed test: the
  run was stopped, killed or crashed. The first time the gate stops like a timeout ("The gate's test run was cut off
  ..."), with no finding and no retry used, and runs again. A second time in the same run it is the finding
  `tests.cut-off`. `tests.count` is never reported for such a run. Do not read a count from it.
- **Waiting for another task's gate is not the task's time.** Two gates with the same base share one base run; the
  second waits. The wait is in the gate log ("-> waited 27 min for the other task"), stored as the step `gate-wait`
  and in `pool_task_waits`, and `TaskBudget` takes it off the hours.

**Other idle time does not count either (task 817, ADR 0090).** `taskHours` counts active time only. Parked, queued,
held (the master's decision window) and usage-limit intervals are stored per task with a kind in `pool_task_waits`; the
interval still going on is in `pool_task_idle`. A wait without a kind is a gate wait. When a task has stored run steps,
its active time is never more than the time they took. In Autopilot mode the parked re-check puts back a task whose
budget ended on hours alone and whose active time is under the cap.

Not done yet: the pipeline page does not show `gate-wait`, and its Gate chip still spans the wait.

Decision: ADR 0052 (D-106). See also `testing/a-gate-timeout-is-not-a-task-failure.md`. Reference: `docs/GATE.md`.
