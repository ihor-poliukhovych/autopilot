---
title: A task can limit its own paths and the merge gate enforces them
kind: feature
tags: [gate, triage, scope, pipeline]
status: current
updated: 2026-12-07
sources: [685, 856]
roles: [triage, implementer, reviewer]
---
# Task scope paths

Task 685 said "Only this one Markdown file may change", the implementer changed `src/**` anyway, the reviewer approved
it and only failing tests stopped it (ADR 0061, D-115).

- Triage fills `taskPaths` (globs) only when the task text clearly limits the change. A `Paths:` line in the task text
  wins over it. Empty means no extra limit.
- `MergeGate` rule `scope.task-paths` rejects any changed file, or a rename's old path, outside those globs, on top of
  the project `writablePaths` check. Test files are not exempt.
- The one exception is the task's own mockup, `docs/design/task-<id>-mockup.html` for this task's id only: Autopilot's
  Spec step writes and commits it as the first commit of the branch, so it is never the implementer's change (task 856).
  `TaskScope.IsOwnMockup` compares the exact path; another task's mockup is still outside.
- The implementer and reviewer prompts name the paths. `writePaths` stays an estimate used for scheduling only.

Tests: `MergeGateTests` (task-paths cases), `TaskPathsTests`, `PromptAndParserTests`.
