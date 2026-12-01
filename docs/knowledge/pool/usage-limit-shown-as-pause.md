---
title: A usage limit is shown as a pause
kind: feature
tags: [pool, pause, usage-limit, ui]
status: current
updated: 2026-11-30
sources: [569]
roles: [triage, implementer, reviewer]
---
# A usage limit is shown as a pause

- `AgentRunRecord.StoppedByUsageLimit` and `RunRecord.StoppedByUsageLimit` decide it from the stored message; the
  page uses the dot, chip and log state `paused` (amber) (D-063).
- In an unattended pool `PoolRunner` writes only `PauseInfrastructure` for a limit, with the pause length.
- The header banner is `wwwroot/js/pausebanner.js` over `GET /api/pauses`. Do not poll `GET /api/claude/account`:
  it makes a real Claude Code call.
