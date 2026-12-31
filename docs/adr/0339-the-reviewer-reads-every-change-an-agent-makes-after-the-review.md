# 0339. The reviewer reads every change an agent makes after the review

## Status

accepted

## Date

2026-12-31

## Context

A gate that fails only on the build or the tests gives the implementer one fix round on the same branch (task 641). To save a reviewer
run, the reviewer read the change again only after its own findings or after an uncovered acceptance test. Conflicts with the base branch
that an agent resolved in front of the gate were not read either. The verdict and the shipping risk of such a change were about an
earlier head, while publishing, auto-merge (ADR 0235, ADR 0246) and a later delta attempt (ADR 0056) use them for the head they get.

## Decision

Whatever an agent commits after the review step is read before the gate builds it:

- After a fix round of the gate that committed something, the reviewer reads the part since its last review (ADR 0153) and rates the whole
  change. The new verdict and shipping risk replace the earlier ones. After a fix of a failed build or test, the notes and the acceptance
  results stay unless the new answer says otherwise.
- After an agent resolved conflicts in front of the gate, the reviewer reads the whole change.
- When the reviewer approves such a change and a second opinion had run, the second opinion is asked again.

A round in which the implementer says that the check still fails is rejected on the facts the gate has (ADR 0052), so nobody reads it. A
merge that git makes without an agent, a renumbered decision record (ADR 0053) and regenerated files need no new review.

## Consequences

Good: the verdict, the shipping risk and the second opinion belong to the change that is published.

Bad: a change whose build or tests failed at the gate costs one more reviewer run, and one more second opinion when the project uses it. A
change whose first gate passes costs the same as before.

## Alternatives considered

- Only turn auto-merge off after such a round: rejected, because the pull request would still show a verdict on other code, and a delta
  attempt would still stand on it.
- Read the whole change after every fix round: rejected, ADR 0153 explains why a later round reads only the fix.
