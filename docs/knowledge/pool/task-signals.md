---
title: Task signals, the self-check looks at each running task
kind: feature
tags: [pool, self-check, pool-master, autopilot-mode, cli, ui]
status: current
updated: 2026-12-08
sources: [830, 791, 431]
roles: [triage, implementer, reviewer]
---
# Task signals

At each self-check (`pool.selfCheckMinutes`) the pool also looks at every running task and writes a `TaskSignal`
pool event when a task looks stuck (ADR 0054). `TaskSignalSensor` in `src/Autopilot.Core/Pool/TaskSignals.cs` is
plain code: it reads `checkpoint.json`, `review-rounds.json`, `gate.json` and `runs.jsonl` of the task's run
folder and the task's budget. It makes no model call and changes nothing. It runs with Autopilot mode on or off.

## Kinds

- `same-finding` (problem): the same reviewer finding (same file) is open in two rounds on an unchanged head, or
  the same gate rule failed twice on it.
- `gate-without-approve` (warning): the reviewer's last verdict for the head is not Approve and the gate is next
  or has started.
- `no-commit` (warning): no new commit for `pool.taskSignalNoCommitHours` (default 3, at least 1) while the task
  runs. The setting is next to the self-check timer in the Pool settings and under "More options" on the
  Settings page.
- `budget-half` (warning): more than half of the task's run or hour budget is used and no gate has passed.

One signal per task, kind and head. A new one comes only after the head changes. Stored signals are the memory
for this, so a pool restart does not repeat them.

## What acts on a signal

- Autopilot mode off: nothing. The signal is written and shown.
- Autopilot mode on: a signal with the verdict problem gets one decision of the pool master
  (`TaskSignalActor` in `TaskSignalDecisions.cs`): park the task for a person with the reason, one more attempt
  with a note (once per task), or leave it. Warnings are not acted on.
- A task about a topic a person always decides (`pool.alwaysAsk`, `pool.master.stayHuman`, the built-in
  categories), about security or authentication, or one that writes a risk path is parked without asking the
  model.
- The decision has the kind `task-signal`. It is listed with the other master decisions (Inbox, `autopilot pool
  decisions`) and has Undo: a parked task goes back in the pool, the note of an attempt is removed.
- A task parked this way has the park code `SignalParked` and a reason that starts with "Stopped after a task
  signal".

## Where to read them

- `autopilot pool signals` (`--json`, `--hours N`, `--since`, `--until`; default the last 24 hours): task id,
  kind, verdict, head, time, facts and evidence paths.
- The Inbox lists one item per running task: its newest signal of the last 24 hours, with the facts and the
  evidence paths. A person can dismiss it (see `docs/knowledge/ui/inbox-page.md`). Dismissing only hides the Inbox
  item: the pool master, the CLI and the timeline are not affected.
- The Pool card shows only the link "N signals in the Inbox" (hidden when there is none), from `inboxSignals` in
  `GET /api/projects/{key}/pool/status`. The status still has every signal of the last 24 hours in `taskSignals`.
- The pool timeline shows each signal as one line.

## Limits to know

- The run folder does not store the head of each review round. The sensor remembers per task which rounds it saw
  on the current head; after a restart it starts from the round under review.
- Tests replay a trimmed copy of task 762 from `tests/Autopilot.Core.Tests/Pool/Resources/task-762`.
