# 0023. The UI needs no sign-in on this computer

## Status

accepted

## Date

2026-11-27

## Context

This record was D-020 in DECISIONS.md. Its text is kept as written there, under Decision.

## Decision

The tool runs on one local machine and is not hosted, so a one-time link in a log was friction
without much protection. The UI now listens on loopback and needs no key. The protection stays,
invisible: a strict `Host` check (DNS rebinding) and an `Origin` plus custom header check on every
change. A persistent key (`ui.requireKey`, `autopilot ui link`, a one-year cookie) is opt-in for
shared machines and mandatory off loopback. The port is picked once per machine from 5100-5999 and
saved in the workspace so the address is stable. `autopilot ui install` starts it at sign-in with
per-user means only (Startup script, systemd user unit, launchd agent). Tracker lists are cached
for 30 seconds and refreshed in the background, so a page does not wait for the tracker each time.

## Consequences

None recorded separately in DECISIONS.md.

## Alternatives considered

None recorded separately in DECISIONS.md.
