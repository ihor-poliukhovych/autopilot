# 0086. A rewritten task starts from base, and a red base or a usage limit is not an attempt

## Status

accepted

## Date

2026-12-06

## Context

Task 685 asked for a docs-only audit. Attempts 1 to 4 (3 December 2026) wrote loader code anyway. The pool master then
shrank the task twice ("rewritten as a simpler task", ADR 0046), but attempts 5 to 7 (6 December) were still "continued
from attempt N" of the old branch. The old diff (about 16 KB in 13 files) conflicted with
`integration/20261205-group-767` on every merge. A post-merge test run failed with 47 Web tests that had nothing to do
with the task (a file the base lacked), and each such failure became a new attempt. Two attempts were lost to the
5-hour usage limit, which also used runs of the budget.

## Decision

- **A rewrite starts from base.** When the pool master rewrites a task as a simpler one with a fresh budget, the pool
  leaves a marker in the task's run folder (`fresh-start.txt`, `FreshStart`). The next attempt whose checkpoint has a
  different text hash (or no checkpoint) creates its branch from the base commit, not from `autopilot/<id>-attempt-N`.
  The attempt branches of the old text stay unchanged as a reference, and the run log says so. The marker is used once;
  later attempts continue the new work as before. A delta attempt (ADR 0056) is not changed: it continues the kept
  branch, because the gated head is on it.
- **A kept branch with foreign files is rebuilt, not merged.** Before the base is merged into a continued branch, the
  diff of the kept branch against its merge base is compared with the task's paths (a `Paths:` line in the text, else
  the triage `writePaths`). When it touches a file outside them, the base is not merged: the branch is rebuilt from the
  base commit with only the changes to allowed files taken over, and the run log names the dropped files. Without known
  paths nothing changes.
- **A red base is not the task's failure.** When the test run after a resolved conflict fails only in tests whose names
  match no file the task touched, the same tests run once on a clean base worktree. If they fail the same way, the task
  is parked with the new park code `BaseRed` (a person decides, the re-check does not put it back) and no attempt is
  counted. If base passes, the failure counts as before.
- **A usage limit uses nothing.** An agent result with a usage-limit error pauses the pool until the parsed reset time
  (as before) and now also gives back the run it reserved (`PoolStateStore.ReleaseAgentRun`). The attempt counter was
  never raised for it.

## Consequences

Good: a rewritten task is no longer dragged down by the code it was rewritten to avoid; a branch that wandered outside
its paths cannot keep conflicting; a broken base stops costing attempts; a usage limit costs no budget.

Bad: the match from a test name to a touched file is by name (the file's name without extension inside the test name),
so it is a heuristic and only reads failures that the test output names (`Failed <name>` lines). Files a rebuilt branch
drops can hold work the task needed, which is why the old branch is kept. One more park code and one more marker file.

## Alternatives considered

- Compare the hash in the pool state instead of a marker: the pipeline does not read pool state, and the marker keeps
  the rule inside the run folder like `green-commit.txt`.
- Delete the old attempt branches on a rewrite: work is never lost (ADR 0046), and a person may want the reference.
- Count a red base as a retry: it repeats the failure at the price of an agent run each time.

## Note (merge of the integration branch into main)

The clean-base re-run of failed tests ran inside the check after a resolved conflict. That check now runs the build only (ADR 0069), so the re-run was removed with it; `BaseRedReason` and the `BaseRed` park code stay in place but nothing sets them yet. Bringing the red-base check back for a test failure the gate finds is open.
