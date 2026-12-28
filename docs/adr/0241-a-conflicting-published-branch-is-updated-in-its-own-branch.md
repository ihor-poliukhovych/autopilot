# 0241. A conflicting published branch is updated in its own branch

## Status

accepted (the gate of the update is replaced by [0301](0301-a-conflict-update-of-a-published-branch-runs-the-full-merge-gate-against-the-new-base.md))

## Date

2026-12-20

## Context

ADR 0227 puts a published task back in the pool when its pull request conflicts with main, and the rebuild runs on a new
`-attempt-N` branch. ADR 0230 closes the old pull request when the new one opens. For a conflict only in a generated file
that is a full agent run and a second pull request for what a command can fix (issue #781).

## Decision

- When `PoolConflictRequeue` finds a published task whose single open pull request conflicts, it first asks
  `PublishedBranchUpdater` to update the task's own branch. The updater fetches the branch and the base, merges the base into the
  branch in a temporary worktree and pushes the same branch without force, so the same pull request is updated. No `-attempt-N`
  branch and no second pull request are made.
- A conflict only in files that match `gate.generatedPaths` is resolved without an agent: the branch's version is kept and
  `commands.regenerate` runs after the merge (a file no command regenerates stays as the branch had it).
- A conflict in any other file starts one agent run on the same branch (the pipeline's conflict resolver). Files that match
  `gate.generatedPaths` in the same merge are still resolved by code.
- The gate (the project's build and test commands) runs on the merged tree before the push. When it, the regeneration, the agent
  or the push fails, nothing is pushed and the task takes the way of ADR 0227: it goes back in the pool for a rebuild.
- `docs/adr/README.md` and `DECISIONS.md` keep `merge=union`; no special resolution is added for them. A migration number taken
  twice is not renumbered by code: it is a conflict like any other, and a person decides on a rule for it.

## Consequences

Good: a generated-file conflict costs no agent run, no new branch and no extra pull request; a code conflict is resolved where
the work already is.

Bad: the gate here is the build and test commands, not the full merge gate with its review evidence. The updated branch is not
reviewed again; a changed pull request is still checked by the project's CI and by the person who merges it.

## Alternatives considered

- Always rebuild on a new `-attempt-N` branch (ADR 0227 alone): rejected, it costs an agent run and a second pull request for a
  conflict a command can fix.
- Renumber a duplicate migration automatically: rejected, it needs its own setting and decision; left to a person.

## Relation to other records

ADR 0227 stays in force for every case this record does not handle (a failed update, a fork, several open pull requests, no
agent). ADR 0230 is not changed: the rebuild path still closes the old pull request; this path never opens one.
