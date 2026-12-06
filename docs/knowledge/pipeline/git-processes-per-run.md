---
title: How many git processes a pipeline run starts
kind: feature
tags: [git, performance, windows, pipeline]
status: current
updated: 2026-12-06
sources: [D-100]
roles: [implementer, reviewer]
---
# How many git processes a pipeline run starts

Every `git` call of `GitClient` is its own process. On a loaded Windows computer starting one took 0.25 to 0.6 s
(measured 5 and 6 Dec 2026), so the number of calls matters more than what each call does. The decision is D-100.

## One run, measured in a test (`PipelineTests`, one review round)

About 41 calls by the pipeline:

- Each commit: `add --all`, `reset` of install folders and run output, `status --porcelain`, `commit`, `rev-parse HEAD`.
  The two resets were one call each until D-100.
- Each worktree add: `config --local --get core.longpaths` (until D-100 every time; now once per `GitClient`), then
  `worktree add`, then `rev-parse --git-path info/exclude`.
- `fetch <remote> <base>` before the run, also in a project without that remote (it fails with a warning).
- `rev-parse --verify` of the base and its remote ref, several times per run.

## What D-100 saves

In one full run of the CLI tests the merged reset saves about 2 % of all `git` calls and the remembered
`core.longpaths` about 2 %. Most calls stay: each has its own reason, for example the read before the write of
`core.longpaths` (bug #578, a race for `.git/config.lock`).

## Not changed

- The base fetch without a remote: checking for the remote first costs a call in every project that has one.
- The repeated base lookups: their results can change between steps of a run.
