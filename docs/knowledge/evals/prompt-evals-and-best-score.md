---
title: Measuring a prompt change (keeper evals, best score per prompt)
kind: feature
tags: [evals, knowledge-keeper, prompts]
sources: [task 726, task 727, 726, 727]
updated: 2026-12-05
---

# Measuring a prompt change

Two tools let a role prompt be measured before and after someone changes it.

## Knowledge keeper evals (task 727)

- Fixtures are under `tests/Autopilot.Core.Tests/Knowledge/KeeperEvals/` (at least 5 cases, one expects an empty
  proposal list). The grader is in `src/Autopilot.Core/Knowledge/`.
- A proposal matches an expected one when its **kind and path** match. Content is not compared. The grader reports
  precision and recall.
- The grader's tests use a fake `IAgentRunner`, so no model runs in the test suite.
- They are not under `.autopilot/evals` on purpose: that path is protected and an agent cannot write there.
  Moving them there is a decision for a person.

## Best score per prompt in the eval report (task 726)

- `EvalReport` stores the best pass@1 per role prompt hash next to the eval results.
- `case.json` can carry an optional holdout split.
- The report shows "vs best" and "not better" when a new prompt does not beat the best earlier score by more than a
  fixed, configurable noise margin.
- Advice only: it never blocks a PR.
- The Lab line from the task is not built; it waits until a Lab page exists.

## Traps

- A score belongs to a prompt hash. Any edit to the prompt or its schema starts a new hash with no best score yet.
- The tasks named acceptance tests "under task B/C/D" that do not exist. The tests inside each task are the
  acceptance tests for now.
