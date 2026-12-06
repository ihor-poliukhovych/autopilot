---
title: Antivirus scans of files the tests write
kind: feature
tags: [testing, performance, windows, sqlite, node]
status: current
updated: 2026-12-06
sources: [D-101]
roles: [implementer, reviewer]
---
# Antivirus scans of files the tests write

On Windows, Microsoft Defender scans a file when a process closes it after writing. Tests that write many small
files pay for each scan. The decision is D-101; the rule for SQLite is in `docs/TESTING.md`, "Shared process state".

## What was measured (6 Dec 2026, two-minute Defender recording, pool gate runs going)

- 57,605 real-time scans, 263 s of scan time. `git.exe` hardly appeared.
- `.js`: 15,325 scans, 124 s. The busiest processes were Web test hosts: `TasksHarness` copied about 115 files (every
  page module, the fake DOM, the harness) into a new folder for each test.
- `.db-journal`: 26,511 scans, 81 s, from SQLite test workspaces. A new workspace applies 25 migrations, each in its
  own transaction, and every transaction writes and deletes a journal file.
- `.log`, `.json` and `.db`: about 35 s together.

## What changed

- Test databases keep their journal in memory: `SqliteJournal.InMemory`, set by `TestDatabases.cs` in the Core, Web and
  CLI test projects. Product code never sets it: a journal in memory can leave a database broken after a crash.
- `TasksHarness` builds its folder once per test host and runs every scenario in it.

Measured at the same time on the same computer, `main` against the change:

| Tests | Before | After |
|---|---|---|
| Web tests (1,571) | 9 m 34 s | 6 m 42 s |
| Core tests (3,313; 3,314 with the new journal test) | 10 m 33 s | 9 m 34 s |

## Not changed

- About 20 other Web test classes still copy three to six modules per test.
- The product's own database keeps SQLite's default rollback journal.
- Defender settings: Human chose a fix in the tests.
