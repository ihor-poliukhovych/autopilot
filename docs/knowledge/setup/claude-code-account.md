---
title: The Claude Code account the agent runs use
kind: feature
tags: [setup, settings, claude-code, sign-in, usage-limit]
status: current
updated: 2027-01-02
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

## When a sign-in is not seen

The sign-in is stored for one config folder: `~/.claude`, or the one in `CLAUDE_CONFIG_DIR`. The check and the agent
runs start `claude` with an allow-list environment (`ClaudeEnvironment`), so any variable that says where the sign-in
is must be on `AccountVariables`: the two config folder variables, `USER` and `LOGNAME`. On macOS the sign-in
Terminal is pinned to the same folder, because it loads the shell profile. A folder set only in the profile is not
used: start Autopilot with the variable. A site started at sign-in (`autopilot ui install`) has no profile variables.

The Settings block and the agent's sign-in error name the program, the config folder and the command that signs in
for them. To find a mismatch, compare with the person's own terminal (none of these prints a secret):
`which -a claude`, `claude --version`, `echo "$CLAUDE_CONFIG_DIR"`. Not passed on purpose: `ANTHROPIC_*` and token
variables, so a sign-in that lives only in such a variable is not seen. See D-066.

When the account hits its usage limit ("You've hit your 5-hour limit", "weekly limit") or loses its sign-in,
the pool pauses at the first agent that meets the error, whether it is triage, the implementer or the pool
master. The task keeps its place in the queue and no retry is used; the pool waits until the reset time in the
message. The Inbox shows one "paused" item for the whole pause; that item and the banner offer "Add a sign-in", which
opens a new login in its own config folder and leaves the others as they are (ADR 0074). Settings, Sign-ins, lists every
sign-in with its state (ready, at limit until HH:mm, plan ended or a payment is due, signed out) and last use, and removes one after a confirmation.
See D-040 and D-041.

A sign-in whose plan ended or whose payment is due still counts as signed in, but no run works on it. Pay or renew the plan; a new
login does not help. The pool skips it, runs on the other sign-ins and tries it again after 30 minutes (ADR 0349).
