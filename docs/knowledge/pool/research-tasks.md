---
title: Research tasks, the report and the proposals in the feature's group
kind: feature
tags: [pool, research, groups]
status: current
updated: 2026-12-04
sources: [699]
roles: [triage, implementer, reviewer]
---
# Research tasks

A task with the label `research` in the pool is done by the research agent (`PipelinePoolResearch`), not by the
implementer. It reads the sources named in the task and the repository, and changes no code.
In a pool run the repository it reads is the pool's integration branch, in its own detached worktree
(`@research-...`), never the project folder: files that exist only there, such as untracked drafts, are not seen,
so a proposal cannot point at a file the implementer will not have (D-085).

## What a run leaves

- The report in `research/<number>.md` of the project's workspace folder, with a "Not read" part for every source
  it could not read.
- One task per proposal, with the label `proposal`. Nothing puts a proposal in the pool: a person reads the report
  and adds the ones worth doing (for example with "Run pool for this group").
- Each proposal task carries its own `## Acceptance tests` section and a description that stands alone. Triage and
  the pool master read the task, never the report, so a proposal that only said "the tests are in the report" was
  parked for a person (task 724, D-084).
- A comment on the research task: "Report ready: ..." with the proposal numbers. The research task stays open; only
  a person closes it.

## Where the proposals go

The proposals stay with the feature they came from:

- the research task is in a group (a feature): the proposals go into the same group, next to it;
- the research task has no group: the proposals go under the research task itself.

So a feature is one group page with its proposals in the list "Inside this group" and one "Run pool for this group"
for all of them. "Run pool for this group" adds only the open leaf tasks of the group:

- a research task without a group becomes the group itself, so a group run takes only its proposals;
- a research task inside a group is a leaf of it: close it before the group run, or the research runs again. Before 4 Dec 2026 the proposals were
created without a parent and had to be found one by one.
