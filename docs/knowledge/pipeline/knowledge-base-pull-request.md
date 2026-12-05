---
title: The knowledge base pull request and the numbers of accepted ADRs
kind: rule
tags: [knowledge, adr, pull-request]
status: current
updated: 2026-12-05
sources: [175]
roles: [implementer, reviewer]
---
# The knowledge base pull request and the numbers of accepted ADRs

Proposals accepted in the UI collect on the `kb/updates` branch and its one draft pull request (ADR 0030); a person
merges it.

- Its title is made the way the pipeline titles its own pull requests (D-093): `docs(kb): knowledge base updates` in a
  project with conventional commits, so a repository that checks pull request titles accepts it. A project with plain
  commits keeps its title template (`[autopilot] Knowledge base updates` by default).
- The keeper picks an ADR number when it writes the proposal, from what it saw then. Proposals written at the same
  time, or a record that reached the base branch meanwhile, can name the same number. On accept, a new ADR whose number
  is taken in `docs/adr` on the branch gets the next free one, in its file name and in its `# NNNN.` heading. A free
  number is kept.
