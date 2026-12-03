---
title: Task events pushed to another system
kind: feature
tags: [sync, outbox, command-hook, inbox, external-id]
status: current
updated: 2026-12-03
sources: [588]
roles: [implementer, reviewer]
---
# Task events pushed to another system

When a task with an external id reaches an event in `sync.onChange.events`, the pool runs the owner's command with
the event as JSON (D-077). What a person sets and the payload: `docs/SYNC.md`.

## How it works

- **Config.** `SyncConfig` (`sync.onChange`), checked by `ConfigLoader` (unknown event, command without events and events
  without a command are problems).
- **Hook.** `PoolRunner` publishes `queued`, `started` and the final event of each task to `OutboundSyncService`.
  A publisher that throws never fails the pool.
- **Outbox.** `SyncOutbox` stores each event before the command runs (`ProjectPaths.SyncOutboxFolder`). The
  idempotency key is the file identity, so a repeat is not stored twice and a delivered key is not sent again after a restart.
- **Run.** The command goes through `ShellRunner` with `ChildEnvironment` and the project's `passEnvironment`; 10 s timeout, then it is killed.
- **Retry.** After 5 s, 30 s, 2 min, 10 min, with an injectable delay (tests use no real sleep). The waits run beside the pool.
- **Warning.** `SyncWarningStore` holds one warning per project; the Inbox shows one "Sync" entry (`InboxKinds.SyncFailing`)
  until a delivery succeeds.
- **Log.** `SyncLog` reads the outbox for `autopilot sync log` and the Settings page ("Sync deliveries").

## Traps

- A new event must be added to the documented list, the config check and docs/SYNC.md together.
- Never log the command's output or the payload text; only the exit code and a short error line are kept.
- Do not give the command more environment than `ChildEnvironment` plus `passEnvironment`.
