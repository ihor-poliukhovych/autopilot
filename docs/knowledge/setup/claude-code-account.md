---
title: The Claude Code account the agent runs use
kind: feature
tags: [setup, settings, claude-code, sign-in, usage-limit]
status: current
updated: 2026-11-29
sources: [569, 209]
roles: [implementer, reviewer, pool-master]
---
# The Claude Code account the agent runs use

Every agent run (triage, implementer, review, the pool master) starts `claude` from PATH, so all of them use
the one Claude Code sign-in of this computer. It lives in the Claude Code config folder of the user, not in
the project or the workspace. Signing in to another account in the Claude desktop app does not change it.

Settings, group "Claude Code account", shows the email and plan of that sign-in (`GET /api/claude/account`,
from `claude auth status`; no tokens). "Sign in again" (`POST /api/claude/login`) opens `claude auth login`
in a console window; the person signs in there and in the browser. The block reads the account again until
it changes. The pool uses the new account from its next agent call.

When the account hits its usage limit ("You've hit your 5-hour limit", "weekly limit") or loses its sign-in,
the pool pauses at the first agent that meets the error, whether it is triage, the implementer or the pool
master. The task keeps its place in the queue and no retry is used; the pool waits until the reset time in the
message. The Inbox shows one "paused" item for the whole pause, and both that item and the pause block on the
Pool page offer "Sign in with another account". See D-040 and D-041.
