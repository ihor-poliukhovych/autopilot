# 0061. A task may limit its own paths and the merge gate enforces them

## Status

accepted

## Date

2026-12-06

## Context

Task 685 said "Only this one Markdown file may change". The implementer changed loader code in `src/**`, the
reviewer approved it, and nothing caught the breach until tests failed; that started a seven-attempt loop. The gate
checked only the project-wide `writablePaths`, so a docs-only task that edited `src/**` passed the scope check.
`writePaths` in the triage result is only an estimate the pool uses to run tasks with disjoint paths together; it is
not a limit.

## Decision

The triage result has an optional `taskPaths`: globs this one task may change, filled only when the task text clearly
limits the change ("only this file", "docs only"). `MergeGate` adds the rule `scope.task-paths`: every changed file
(and the old path of a rename) outside those globs rejects the change, with a message naming the allowed paths. The
implementer and reviewer prompts name the paths when present. Empty or missing `taskPaths` means no extra limit, and
the project `writablePaths` check stays as it was. Older stored triage records without the field load as before.

## Consequences

Good: a scope the task text states is enforced by code, not by the reviewer's reading; the agent is told before it writes.

Bad: triage can set the limit too narrow (for example forget a new test file); the rejection then shows the file and
the allowed paths, and a person can re-triage. The triage prompt text changed, so its version changed.

## Alternatives considered

Reuse `writePaths` as the limit: rejected, it is an estimate for scheduling and is often wider or narrower than the
task text. A reviewer-only check: rejected, the reviewer approved the breach in task 685.
