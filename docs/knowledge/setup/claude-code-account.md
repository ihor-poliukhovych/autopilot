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

When runs fail with "You've hit your 5-hour limit", check this group first: the account named there is the
one that is out of usage. See D-040; the automatic pause on a usage limit is task 569 (with 209).
