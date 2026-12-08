# 0114. Uncertain naming findings are asked, not defaulted

## Status

proposed

## Date

2026-12-08

## Context

Adding a project starts from an analysis of the folder (ADR 0020). ADR 0105 made the auto setup apply a naming
pattern from the git history when it reaches 60% and otherwise keep Autopilot's defaults, with the reason. A
pattern at 40% or 50% is not noise: it is what a part of the history does, and silently using the default hides
that from the person (issue #299, task #874). The pool master first proposed a 0.9 threshold for applying; that
would have turned off the automation ADR 0105 already delivers for most repositories, so the 60% threshold stays.

## Decision

The auto setup sorts each naming finding (branch, commit, pull request title) by its confidence:

- 0.6 and above: applied with its evidence, as in ADR 0105.
- From 0.3 to below 0.6: not applied. The "Conventions confirmed" decision becomes `needs-person` and its reason
  asks one concrete question per finding, for example "branches look like "task/<id>" in 4 of 9: use
  "task/{id}"?". The item stays open until a person sets the naming in Settings or skips it. Findings of 0.6 and
  above in the same run are still applied.
- Below 0.3: the default stays, with the reason, and nobody is asked.

Only patterns that can become a template are asked about (a branch pattern needs `{id}`; a plain commit style needs
none). Repository assets and the Code style proposal are unchanged.

## Consequences

Good: a person is asked only where the repository is half-clear, and sees the evidence for the question.

Bad: a repository with a mixed history keeps its checklist item open until a person answers or skips it.

## Alternatives considered

- Apply from 0.9 and ask below it: asks about most repositories ADR 0105 already sets up by itself.
- Apply the 0.3 to 0.6 band: a minority habit would become the rule for agent branches and commits.
