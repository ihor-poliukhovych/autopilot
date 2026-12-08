---
title: Renaming a project key (autopilot project rename)
kind: feature
tags: [setup, project, cli, workspace, alias]
status: current
updated: 2026-12-06
sources: [640]
roles: [implementer, reviewer, pool-master]
---
# Renaming a project key

`autopilot project rename <old> <new> [--yes]` changes the key of a registered project (ADR 0087, task 640). The product
and this project are called Autopilot; the key `dev-autopilot` was the last place that still said otherwise.

## What it does

- Without `--yes` it is a dry run: it prints the folder move and the row count per table and changes nothing.
- With `--yes` it moves `<workspace>/projects/<old>` to `projects/<new>` and updates the `projects` row, every row of
  every table that has a `project_key` column, and the two settings named after the key
  (`notifications.webhook.secret.<key>`, `pool.runCommand.<key>`) in one SQLite transaction. The transaction commits
  after the folder moved; a failure of either undoes the other.
- The old key is stored in `project_aliases` (alias, key). Earlier aliases follow the project to its newest key.
- `--project <old>` resolves to the project, and a note on stderr names the new key. `/api/projects/<old>/...` is
  rewritten to the new key before routing (`WebUi.ProjectAliasRewrite`), and the UI redirects `#/p/<old>/...` to
  `#/p/<new>/...` keeping the rest of the address (`withProjectKey` in `routes.js`).

## What it refuses

- A pool run, a job or a triage of the project is active: the project lock is held by a live process, a pool heartbeat
  is alive, or a task or triage lock is held by a live process. Pause the pool first.
- The new key is invalid (`ProjectRegistry.IsValidKey`), is a project, is an alias, or its folder exists.
- The old key is unknown, or equals the new key.

## What it does not do

- It does not rename the repository folder on disk.
- It does not rename operating system schedule jobs (`autopilot-<key>`) or the text of saved automations that name the
  old key (`--project dev-autopilot` still works through the alias). Run `autopilot schedule on` again after the rename.
- The alias table is created on first use, not by a numbered migration, so an older running pool keeps working.

## Renaming `dev-autopilot` to `autopilot`

Pause the pool, run `autopilot project rename dev-autopilot autopilot --yes`, then start the pool again with
`--project autopilot`.
