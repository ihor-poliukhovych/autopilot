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
  change. The new verdict replaces the earlier one. When the reviewer had approved the change before the round, it now read only a part, so
  the higher of the two shipping risks counts (a missing one holds auto-merge, ADR 0246), the notes of both answers are kept, and an
  acceptance result stays when the new answer does not name that test. After a round for acceptance tests only the new results count.
- After an agent resolved conflicts in front of the gate, the reviewer reads the whole change, also in a delta attempt (ADR 0056). Conflicts it
  did not resolve are undone together with everything else it changed: the branch goes back to its commit, and files git does not track and does not ignore
  are deleted, untracked repositories too.
- When the reviewer approves such a change and a second opinion had run, the second opinion is asked again. If it then does not run,
  the earlier one is not shown and auto-merge is held (ADR 0247).

A round in which the implementer says that the check still fails is rejected on the facts the gate has (ADR 0052), so nobody reads it. A
merge that git makes without an agent, a renumbered decision record (ADR 0053) and regenerated files need no new
review. The commit of regenerated files leaves out every file that was uncommitted before the commands
ran, also one a command changed again; a commit hook that puts it back is a `generated.regenerate` finding.

## Consequences

Good: the verdict, the shipping risk and the second opinion belong to the change that is published.

Bad: a change whose build or tests failed at the gate costs one more reviewer run, and one more second opinion when the project uses it. A
change whose first gate passes costs the same as before.

A reviewer who asks for changes in a test fix starts one more fix round, so one gate can have two: one after the tests and one after the
review. The cap of the run (`FixRoundCap`) counts both; when it is used up, the change is rejected.

## Alternatives considered

- Only turn auto-merge off after such a round: rejected, because the pull request would still show a verdict on other code, and a delta
  attempt would still stand on it.
- Read the whole change after every fix round: rejected, ADR 0153 explains why a later round reads only the fix.
