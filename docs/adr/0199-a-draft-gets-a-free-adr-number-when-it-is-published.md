# 0199. A draft gets a free ADR number when it is published

## Status

accepted

## Date

2026-12-16

## Context

ADR 0053 renumbers a task's record after every merge the pool makes between a task branch and its base. That covers
a branch that merges its base. It does not cover a draft that is published without merging the base again: main can
take the number after the last merge, and two drafts of one pool run can both hold a number that is still free on the
base. In one night five drafts or branches clashed this way, and a person renumbered each by hand (file name,
heading, index row, references) before its pull request could merge.

## Decision

When the gate passed and the draft is about to be published, Autopilot checks every ADR file the change adds under
`adr.path` (default `docs/adr`) against the current head of the base branch and against the numbers held by other
drafts published in the same pool run. A record whose number is taken moves to the next free number, with the same
rewriting as ADR 0053 (file name, heading, index row, `ADR NNNN` and links on the lines the change added), as its own
commit `docs(adr): renumber NNNN to MMMM`. The numbers the draft ends up holding are kept in memory for the process,
per repository, so the next draft sees them. A project without the folder, or a change that adds no record, is
skipped without a message. The same step runs again for every publish, so a draft that was rebased onto a newer base
is checked against it. The implementer prompt says to write the record with the next free number of the base and
that Autopilot fixes a clash at publish.

## Consequences

Good: a draft needs no person to renumber its record, and two drafts of a run never publish one number.

Bad: the numbers held by other drafts are kept in the process only; a second pool process on the same repository is
not seen, and the repair after merges (ADR 0053) stays as the safety net.

Bad: the renumbering commit is made after the gate, so the gated commit and the published one differ by that rename.

## Alternatives considered

A placeholder number written by the agent and filled in at merge. Rejected for the same reasons as in ADR 0053: it
changes the file name rule, the template and the validator.

A reservation in the workspace database. Rejected: tasks that write no record leave holes, and a person's own branch
does not go through the pool.
