# 0042. The quickstart entry is placed first and changed only through keeper proposals

## Status

proposed

## Date

2026-12-04

## Context

Task 725. Every role should get the same short picture of the project before anything else in its context. The
knowledge base can be edited by hand on the Knowledge page and through keeper proposals. A quickstart that anyone
edits freely drifts from the code and grows past its budget. The task's acceptance tests ("task B") did not exist.

## Decision

`docs/knowledge/quickstart.md` is an entry with `always: true`, kept to about 800 tokens or less.
`KbContextAssembler.Assemble` places it first for every role, ahead of the other chosen entries and search hits.
The rule is that it is changed only through knowledge keeper proposals that a person accepts. For now this is a
written rule only: the editor (`KnowledgeWriter`) does not block a hand edit. Blocking it is a separate item for later.
The ordering tests are in this task.

## Consequences

Good: every agent starts from the same short summary. Changes go through review as proposals, so the text stays
checked against merged work. The change is small and easy to undo.

Bad: nothing enforces the rule yet, so a hand edit on the Knowledge page still works. The quickstart uses part of every
role's token budget. The 800-token cap is a guideline, and code may not check it.

## Alternatives considered

Block edits of the quickstart in the editor now: left for a separate item, because it changes the editor and was not
needed to test the ordering.
Wait for the missing "task B" acceptance tests: rejected, the ordering can be tested in this task.
