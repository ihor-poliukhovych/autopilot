# 0054. The self-check writes task signals, and the master decides once per problem

## Status

accepted

## Date

2026-12-06

## Context

The self-check of the pool (D-039) looks at the pool as a whole: merges, parks in a row, idle slots, the budget.
It does not look at single tasks. Task 762 ran for hours while the reviewer named the same file in round after
round and the implementer answered "I made no change": every pool-wide number looked fine, because other tasks
merged meanwhile. A person saw it only by reading the run folder. The run already stores what is needed to see
this (`checkpoint.json`, `review-rounds.json`, `gate.json`, `runs.jsonl`, the task's budget), so no model is
needed to notice it. D-039 also left the automatic actions for later: the check only wrote and showed.

Limits that must keep working: the self-check is plain code with no model call; the master never does more than
its closed lists allow; topics a person always decides stay with a person; every master decision can be undone.

## Decision

Three parts.

**Sensor.** At each self-check the pool also looks at every running task (`TaskSignalSensor`, called by
`PoolSelfCheck`) and appends a `TaskSignal` pool event when a task looks stuck. The event holds the task id, the
kind, the verdict, the head, the facts as sentences and the paths of the files the facts came from. Kinds:

| Kind | When | Verdict |
| --- | --- | --- |
| `same-finding` | The same reviewer finding (same file) is open in two review rounds on an unchanged head, or the same gate rule failed twice on it. | problem |
| `gate-without-approve` | The reviewer's last verdict for the head is not Approve and the gate is next or has started. | warning |
| `no-commit` | The task runs and has had no new commit for `pool.taskSignalNoCommitHours` (default 3, at least 1). | warning |
| `budget-half` | More than half of the task's run or hour budget is used and no gate has passed. | warning |

One signal is written per task, kind and head: a second one comes only after the head changes. The sensor reads
stored data only, makes no model call and changes no task, branch or setting. It runs on the self-check timer
with Autopilot mode on or off.

**Actor.** While Autopilot mode is on, a signal with the verdict problem leads to one decision of the pool master
for that task (`TaskSignalActor`, `IPoolMaster.DecideSignalAsync`). The master picks from a closed list: `park`
(stop the task's run and leave it to a person, with the reason), `attempt` (let it go on and give the next
implementer run a note; once per task, a second one parks) or `leave`. Code checks the answer (`SignalGuard`): an
answer outside the list, without a reason or without a real note parks the task. A task whose topic is in the
built-in person categories, `pool.alwaysAsk` or `pool.master.stayHuman`, whose text is about security or
authentication, or which writes a risk path is parked without asking the model. The decision is stored as a
master decision of the kind `task-signal`, counts against the master's decision window (ADR 0045), is listed with
the other master decisions and has Undo: a parked task goes back in the pool, the note of an attempt is removed.
While the mode is off, signals are written and shown and nothing acts on them. Warnings are never acted on.

**Reader.** `autopilot pool signals` lists the signals of a time range (default the last 24 hours; `--hours`,
`--since`, `--until`, `--json`) with task id, kind, facts and evidence paths. The Pool page shows the signals of
the last 24 hours under the self-check line, in both modes.

## Consequences

Good: a task that goes in circles is seen within one self-check interval after the second round, with the facts
and the files to open, and in Autopilot mode it stops spending runs without a person. The daily review (task 788)
and a person read the same list. The pool-wide check stays read-only, and the strongest thing the master can do
about a signal is park.

Bad: the run folder does not store the head of each review round, so the sensor remembers per task which rounds
it saw on the current head. After a pool restart it knows only the round under review, and a repeated finding is
seen one round later than it could be. A gate result that was already in the folder at the first look is not
counted. "The same finding" is decided by the file a reviewer finding names, so two different findings in one
file count as one. A park stops a running agent, and the work since its last commit is kept only as far as the
run's own stop handling keeps it.

## Alternatives considered

Ask a model whether a task is stuck: rejected, the self-check must stay cheap and predictable, and the stored
data answers the question.

Let code park the task without the master: rejected for now. The repeated finding can be a reviewer that is
wrong, and the master can read the facts and choose between a note and a park; the decision then has a reason
and an Undo like every other one.

Act on all four kinds: rejected. The three warnings are also true for healthy long tasks; they are shown and left
to the reader.

Store the head in `review-rounds.json`: would make the sensor exact across restarts, but the review round logic
is being changed in other work at the same time; it can follow later.
