# 0096. A planner proposes depends-on links and code refuses circles

## Status

accepted

## Date

2026-12-08

## Context

The pool runs tasks with overlapping write paths one after the other and holds a task until its `depends-on:N` tasks are done.
It cannot see a dependency in meaning: task B uses an API, a type or a setting that task A adds, while their paths do not overlap.
Such links were added by hand. A missing one shows up late: B is built against the old code, fails review or the gate, or conflicts at
merge and needs another attempt.

## Decision

A read-only planner role (`link-planner` in the prompt library, run through the pool master's runner with read tools, no worktree and no
writes) reads the open tasks of a group and proposes links `{task, dependsOn, reason}`. The planner only proposes. Code decides what may
be added: links between ids that are not open tasks of the group, to the task itself, or already present are left out, and a link that
would close a dependency circle is refused with a reason and never added, at proposal time and again when the links are applied.

By hand, the group run summary has "Propose links"; each proposal is a checkbox and Confirm adds the checked ones as labels before the
run starts. In Autopilot mode the group run asks the planner first and the master adds the links, each recorded as a master decision of
kind `depends-on` that the Inbox lists with Undo (Undo removes that label). Only local projects are supported.

## Consequences

Good: a meaning-level dependency is found before the run, not by a failed attempt; a wrong proposal costs a click, not a label; every
automatic link can be undone.

Bad: one more agent run per group run in Autopilot mode (it counts as a master run); the planner can miss a dependency or propose one
that is not real, and a person or Undo has to correct it; tracker projects get no links.

## Alternatives considered

Letting triage mark dependencies per task: each triage sees one task, so it cannot see what another task adds. Adding links without a
person in the dialog: a wrong link holds a task back silently, so the dialog asks and Autopilot mode records an Undo.
