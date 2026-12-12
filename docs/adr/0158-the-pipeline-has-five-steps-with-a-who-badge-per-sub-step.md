# 0158. The pipeline has five steps, with a who badge per sub-step

## Status

accepted

## Date

2026-12-12

## Context

The pipeline drew seven steps (Intake, Triage, Build, Review, Approve, Merge, Done; Spec and Verify where a project
runs them). Two of them held one sub-step each, "Approve" read as the reviewer's approval although it is code checking
facts, the model of a step was written into the chip's text and cut off, and the gate's chips ("Size", "Paths", "Draft
PR") did not match the rules a person can read in [GATE.md](../GATE.md). Issue 509 holds the approved mockup.

## Decision

- **Five steps:** Intake, Build, Gate, Merge, Done. Triage is a sub-step of Intake and Review of Build. "Approve" is
  renamed Gate; its id stays `approve`, so stored addresses, filters and clients keep working. Spec and Verify stay as
  their own steps in the projects that run them. The old names Triage and Review read as Intake and Build.
- **Who did it is a badge:** the family of the model the step's own run stored (OPUS, SONNET), CODE for a step of the
  harness, HUMAN for "PR review". Nothing stored means no badge; no model is read from the configuration.
- **Review rounds:** one round is one "Review" chip. Two or more are groups "Round N", each with the fix round after it;
  only the latest is open. The groups of Build attempts, which were also called "Round N", are now "Attempt N".
- **Gate:** one chip per rule family: Builds (`tests.build`), Tests pass (the other `tests.*`), Scope (`scope.*` and
  `paths.*`), Security (`security.*`, only where the detectors run), Evidence (`evidence.*`). A chip lists its rules on
  hover and names the rule that failed. `gate-checks.txt` stores the failed rules; a file of an older build is read with
  Compile as Builds and Size and Paths as Scope.
- **Merge:** "PR <id>" (the publish step, which was the gate's "Draft PR" chip), "PR review", which waits with an amber
  ring until the pull request is merged, and "Merged". A task the pool merges has no pull request of its own to review
  and keeps Pool branch, Recheck and Merged.

## Consequences

Good: the row is shorter, each step says who did it, and the gate's chips match the documented rules.

Bad: the list's dots no longer show Triage and Review as steps of their own, and a saved filter on one of them now
selects the whole Intake or Build. A pipeline without the security detectors has four gate chips, not five.

## Alternatives considered

- Keep seven steps and add only the badges: the two one-chip columns and the misleading "Approve" stay.
- New step ids (`gate`): every stored filter, address and client of the steps API would need the old id too, for no
  change a person sees.
- Show Security as done where the detectors did not run: the page shows only what ran.
