# 0034. Knowledge keeper prompt changes pass a held-out check run by the reviewer

## Status

proposed

## Date

2026-12-04

## Context

Task 702. The knowledge keeper proposes knowledge base changes after merged tasks, and a person accepts or rejects each
proposal. A change to the keeper's prompt can make its proposals better or worse, and one look at one batch does not
show which. The person's past accept and reject decisions are a ready answer key. Running the keeper is a paid agent
run, and model output varies between runs, so a single run per prompt is not a fair score.

## Decision

- A held-out set of past merged-task batches, with the person's accept and reject decisions, is frozen. A command runs
  the keeper prompt N times on it, scores agreement from the accepted and rejected proposal fingerprints, and stores
  the best score per prompt version.
- A keeper prompt change may merge only when its mean score beats the stored best by a set margin. A candidate below or
  equal to the best is reported as "not better" and the stored best is not overwritten.
- The check is a CLI command that the reviewer runs on a prompt change. It is not built into the merge gate, so no merge
  spends agent runs. The command respects the agent-run budget and stops when it runs out.
- The margin and N are `kb` options with defaults, not constants.
- The held-out batches are never put in the keeper's prompt when it runs on live tasks, so the set stays a fair test.

## Consequences

Good: a keeper prompt change is judged against what people actually decided, over several runs; paid agent runs stay
out of every merge; the step is easy to undo, and gate enforcement can still be added later.

Bad: nothing in code stops a prompt change that skipped the check; it depends on the reviewer running it. The held-out
set ages as the knowledge base and the tasks change, and must be refreshed by a person. Each check costs N agent runs.

## Alternatives considered

- Run the check inside the merge gate: rejected, it would spend paid agent runs on merges and could stall them on a
  used-up budget.
- Fixed margin and N in code: rejected, a project needs to tune them to its cost and noise.
- Merge prompt changes on a single run or on judgement: rejected, model output varies too much between runs.
