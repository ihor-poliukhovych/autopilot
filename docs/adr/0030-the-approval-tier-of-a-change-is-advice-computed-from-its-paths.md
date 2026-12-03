# 0030. The approval tier of a change is advice, computed from its paths

## Status

accepted

## Date

2026-12-03

## Context

Approvals should depend on what a change touches: documentation needs nobody, most code needs one person,
sensitive areas (billing, auth, secrets, migrations, public contracts, the gate and policy files) need more.
Enforcing that touches who may merge, so the pool master limited the first version of task 201 to advice.
The rule that a person merges to the base branch (`merge.by` is `human`, D-013) must hold in every tier.

## Decision

The tier is computed in code from the changed paths by `ApprovalTierClassifier`, from `approval.tiers` in the
project settings (ordered rules, defaults: sensitive, docs, code). The highest tier of any changed file
applies, so a change touching docs and billing takes the billing tier. A declared risk or label can only
raise the tier, never lower it. The policy file and the gate sources are always in the most sensitive tier.

The tier is shown as one line ("code: 1 person needed ... A person still merges.") in `gate.json` and the gate
report, in the body of the pool's final PR, and on parked cards of the Inbox. It is advice only: it does not
change the gate verdict, grants no bot approval and does not merge anything.

## Consequences

Good: a person sees at once how many people a change should have, and why; nothing about merge rights changes,
so the feature can be extended or removed safely.

Bad: nothing enforces the tier yet. Not done, left to the owner: enforcement of the missing approvers, reading
reviewer votes and groups from the tracker, refusing a policy edit made inside the same PR (judging it under
the base branch policy), the Policy section in Settings with a preview, the `autoMerge` option for the docs
tier, and the evidence table by risk class with the unit-test time budget (task 86).

## Alternatives considered

Enforce the full policy at once, including tracker votes and groups: rejected for now because it is an
authorization rule that the owner must review first.

Let the agent declare its own tier: rejected, an agent could lower it.
