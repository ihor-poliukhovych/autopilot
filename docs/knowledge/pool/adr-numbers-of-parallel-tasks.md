---
title: ADR numbers of parallel tasks
kind: feature
tags: [pool, adr, integration-branch, merge]
status: current
updated: 2026-12-06
sources: [762]
roles: [triage, implementer, reviewer]
---
# ADR numbers of parallel tasks

Two pool tasks that start from the same commit both see the same "next free number" in `docs/adr`. When both add a
record, the second one to merge would give the branch two records with one number. The pool repairs this in code
(ADR 0053, `AdrNumberRepair` in `src/Autopilot.Core/Pipeline`); no agent and no person renumbers anything.

## What an agent does

- Give a new record the next free number you see. Do not add a row to `docs/adr/README.md`: it has no list (ADR 0234).
- Do not renumber a record because another branch has the same number, and never keep a copy under a second number.
- After a merge, look at the file name in `docs/adr` before you write the number again: it may have changed.
- Triage does not name a number in its notes ("use 0048" is not needed).

## When the step runs

- After the base branch is merged into the task branch before the gate (step "Catch up"), with or without a conflict.
- After the base branch is merged into a kept attempt branch that a retry continues.
- After a task branch is merged into the integration branch, before the build and tests of that merge.

## What it changes

Only records the task added: files in `adr.path` that are neither on the other side of the merge nor in the merge
base. For each one whose number a record of the other side also has:

- the file moves with `git mv` to the highest number in the folder plus one (two records get two numbers);
- the `# NNNN.` heading gets the new number;
- on lines the other side does not have, in files that differ from the other side: the old file name becomes the new
  one, a link `[NNNN](...file)` gets the new number (the index row), and `ADR NNNN` and `superseded by NNNN` get the
  new number. The words are rewritten only when no record had that number when the task started.

The result is one commit, `docs(adr): renumber 0047 to 0048`, and a line in the run log. With nothing to renumber
there is no change and no commit. Two records with one number that the task did not add, or that are both the
task's, are left for a person or the task's own tests.

## Why the index does not conflict

The index in `docs/adr/README.md` was removed (ADR 0234, which supersedes the index part of ADR 0053). The list of
records comes from the files in `docs/adr`, so two branches that each add an ADR no longer touch a shared line and merge
without a conflict. `DECISIONS.md` still has the `merge=union` driver in `.gitattributes`. Generated files such as
`docs/CLI.md` stay regenerated in the task branch (#659).

## Limits

- A bare number in prose (`0047` without `ADR`) is not rewritten.
- Text outside the repository (an agent's summary, an earlier pull request body) keeps the old number.
- After a renumbering the index rows can be out of numeric order.
- The `D-NNN` numbers in `DECISIONS.md` are not repaired.
