---
title: A worktree isolates files, not ports or shared databases
kind: rule
tags: [pool, worktree, dev-server, port, testing]
status: current
updated: 2026-12-12
sources: [1009]
roles: [implementer, reviewer]
---
# A worktree isolates files, not ports or shared databases

Every task runs in its own git worktree, so its files are its own. Its ports and any database outside the worktree
are shared with the other tasks of the pool and with the person's own work. Only the workspace database is guarded
(ADR 0100).

## Rule

- Before you trust a dev server on a port, check that the answer comes from your own process: start it from your
  worktree and confirm that the process listening on the port is the one you started (or use a free port).
- A server that answers is not proof that it runs your code. It may be another task's server, or an old one, and it
  serves its own files, so a test against it can pass or fail for the wrong reason.
- Do not stop a process you did not start. Say in your doubts that the port was taken.
