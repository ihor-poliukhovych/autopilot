---
title: Autopilot mode, the agent answers questions for a person
kind: feature
tags: [pool, pool-master, autopilot-mode, ui]
status: current
updated: 2026-11-29
sources: [359, 360, 361, 431]
roles: [triage, implementer, reviewer]
---
# Autopilot mode

When it is on, the pool master answers the questions that normally wait for a person, so tasks keep moving.
The categories in `pool.master.stayHuman` (default: secrets, paid) still wait for a person, and merging into
main stays with a person.

## Where it is set

- `pool.master.answerHumanQuestions` in the project's `autopilot.json`, off by default. A pool-level override
  of the same name wins when it is stored (`PoolSettingsResolver`).
- The switch "Autopilot mode: let the agent answer questions for you" on the Pool page and in Settings calls
  `PUT /api/projects/{key}/pool/autopilot-mode`. It writes the project setting and, if the override holds the
  mode, the override too (D-036).
- Turning it on asks first: type `AUTOPILOT` or hold the button for 2 seconds. "Back to normal" turns it off
  at once. While it is on, an "Autopilot mode" badge shows in the top bar and on the Pool page.
- After the switch-on, `wwwroot/js/warp.js` plays a 2-second warp of light streaks over the page; a key or a
  click skips it, reduced motion gets a short fade.

## What the pool does with it

- Each answer is a master decision with `selfAnsweredForHuman`, its category and reason.
- The Pool page lists them under "Answered in Autopilot mode", each with Undo (it reopens the question and
  parks the task again, `SelfAnsweredAudit`). `POOL-REPORT.md` has the same section.

## The self-check

While the mode is on, the pool checks itself every `pool.selfCheckMinutes` (default 20, at least 5; editable
next to the switch on the Pool page). `PoolSelfCheck` is plain code with no model: running or paused, idle
slots and why, time since the last merge, tasks parked in a row since the last merge, tasks parked since the
last check, and the budget. Each check writes one `SelfCheck` pool event. The Pool page shows the last one in
the live block, and a banner only for a problem. The check never changes anything (D-037); automatic
re-queue and pause are not built yet.
