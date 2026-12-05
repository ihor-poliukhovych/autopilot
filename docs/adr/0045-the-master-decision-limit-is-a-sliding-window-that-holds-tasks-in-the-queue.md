# 0045. The master decision limit is a sliding window that holds tasks in the queue

## Status

accepted

## Date

2026-12-05

## Context

Task 747. `pool.master.maxDecisionsPerRun` (default 100) counted the master's decisions per pool run. At the limit the
task was parked with "The master already made N decisions in this run.", and its dependents were parked after it. In
one week of pool data 42 tasks (54 events) were parked this way. Nothing put such a park back: the re-check ignored the
code and stopped at the limit, while the Pool page showed the task as "held" in the Pool group, which says it resumes
by itself. The counter also went up before the check, so refused asks and put-backs by code used up the limit.

Conductor (conductor-oss/conductor) postpones a message that meets a rate or concurrency limit (about 60 s) instead of
failing its task.

## Decision

- The limit is a sliding window: at most `pool.master.maxDecisions` (default 100) decisions in any
  `pool.master.decisionWindowHours` (default 6, 1 to 168). The decisions are stored in the workspace
  (`pool_master_decisions`), so the window holds across runs. The old key `maxDecisionsPerRun` still counts, as the
  limit of the window, while a file has it; nothing writes it.
- Only a decision the master really made counts: an answer (also "leave it to a person"), a review of a used-up park,
  an "already done" check. A master that could not run or gave no answer, a refused ask, and a put-back by code count
  nothing. A caller reserves a place before it runs the master, so parallel asks never go past the limit together.
- At the limit the task is not parked. It stays queued and waits with the `decision-limit` waiting reason in the Pool
  group ("waits for the pool master's decision window: ... it answers again after HH:mm"); its dependents keep waiting
  for it. It starts again as soon as the window has room. An unattended run with nothing else to do waits for the
  window as it waits for a slot, never past `--until`; otherwise the held tasks stay queued for the next run.
- The re-check skips the parks that need the master while the window is full and still puts back parks by code.
- At its start the pool puts back every park of the old per-run limit (code `DecisionLimit`, also inferred from the
  old reason text), with the dependents parked behind them, without touching their failures or reviews.

## Consequences

Good: the limit no longer leaves tasks for a person; tasks go on when the window frees a place, and the page says what
really happens. The limit means the same in a short and a long run.

Bad: an unattended run whose last tasks wait for the window keeps running (and holds the project's run lock) until the
window has room, up to the window's length. The `DecisionLimit` park code stays for old rows.

## Alternatives considered

- Keep a count per run and only stop parking: a long run would still stop answering, and a restart would reset it.
- Pause the pool until the window frees: it would also stop tasks that need no decision.
- Schedule a new start at the window's end instead of waiting: the scheduled start is made for the end of a usage
  limit and does nothing without that pause; a second kind of scheduled start was not worth it here.
