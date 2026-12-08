# 0119. An auto-accepted code style rule goes into the workspace knowledge store

## Status

accepted

## Date

2026-12-08

## Context

Decision record 0105 left the "Style rule accepted" item of the project checklist to a person: the onboarding analysis is a paid
agent run, and accepting its Code style proposal writes `docs/knowledge/rules/code-style.md` into the repository. Task 875 asks
for both to happen by themselves when they are safe. The owner decided on 8 December 2026 that the auto-accepted rule goes into
the workspace knowledge store of decision record 0118, never into the repository's working tree, and that the store is read
next to the repository's entries.

## Decision

1. After a project is added, the web UI starts the onboarding analysis by itself, once, when the analysis is connected, the auto
   setup ran and left the Style rule item undecided, the item is still open, and the project's one agent run is unspent. A
   repository with its own style rule, a stored style document or a known rule is not analyzed.
2. The analyst is given the repository's rule files (`CLAUDE.md`, `AGENTS.md`, `CONTRIBUTING.md`, `.claude/rules/*.md`; at most
   16 KB each and 64 KB together, secrets redacted) and marks each statement of its Code style proposal that contradicts one of
   them in the optional `conflicts` list. The conflicts are kept on the proposal as sources `onboarding:conflict:<text>`.
3. A Code style proposal with no conflict is accepted by Autopilot into the store (`<project data folder>/kb/docs/knowledge/rules/code-style.md`).
   It is stored as an auto setup decision for the item `style-rule` with outcome `applied`, the reason, and an undo (the file, the
   SHA-256 of what was written, the proposal). Undo of the auto setup deletes the file only while it still has that text and
   rejects the proposal, so it is not proposed again. A proposal with a conflict stays pending; the decision is `needs-person`
   and the item names the conflicting rule. A person can still accept it, or copy the store file into the repository.
4. The store is read whenever it holds an entry, not only when `kb.storage` is `workspace` (this amends decision record 0118,
   which read it for workspace projects only). A project keeps writing its own entries where `kb.storage` says.

## Consequences

Good: a new project gets a style rule without a click and without a change to the person's working tree; every automatic step
is shown in the auto setup summary and can be undone.

Bad: the analysis costs one agent run the person did not confirm one by one (the same limits as a confirmed run: one run, 30 steps,
200,000 tokens). The conflict check is the analyst's judgement, so a missed conflict puts a rule in front of the agents that a
person did not read; the summary and Undo are the guard. In a project with `kb.storage` = `repository` the Knowledge page does not
list the store entry yet, though agents and `kb_search` read it. The rule exists on this machine only.

## Alternatives considered

- Write the rule into the repository: it changes the person's working tree without being asked (decision record 0105).
- A separate per-project folder with its own readers: the store of decision record 0118 already mirrors a repository and has the readers.
- Accept a proposal with a conflict and let the repository's rule win: the agents would get two contradicting rules.
