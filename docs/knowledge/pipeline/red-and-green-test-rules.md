---
title: Red and green test rules for bugs, and the hard failures
kind: feature
tags: [pipeline, tests, red-test, green-test]
sources: [472, 473, 474]
updated: 2026-12-05
---

# Red and green test rules for bugs, and the hard failures

The full-pipeline Implement rules were built on the existing code, not in a `Pipeline/Full` folder (that folder never
existed; task texts that name `{P}` or `Pipeline/Full` are outdated).

- **Red test for a bug (task 472).** The step class `BuildBugRedTestStep` was deleted in #695 (the pool never ran it); the
  rule below is not implemented by the pool. The old `RedTestStep` in `AutopilotPipeline.Steps.cs` is unchanged. The failing test must build and fail on the target
  commit through an entry point that already exists, not a method the fix adds; if none is reachable the run asks a
  question instead of opening a pull request. The failing output is kept. When no unit test is possible, the
  reproduction evidence and a post-deploy check (each step marked safe or not safe on prod) are text in the pull
  request: there is no dev environment or deploy in the code. Two failed reproduction attempts block the task.
- **Green test (task 474).** `GreenTestStep` gives the implementer one more fix round after a failed green test, then
  blocks. It builds and tests only the affected projects, found read-only from the changed files and their nearest
  `.csproj`.
- **Hard failures even when green (task 473).** Diff checks next to `RedTestGuard`: editing, skipping or deleting an
  existing test or loosening an assert fails the green step. "Contradicting a record", "an easier check" and the
  reserved matters (stored data, public contracts, scope values) are implementer prompt rules only: the agent must ask a
  question naming the record. They are not detected in code.
