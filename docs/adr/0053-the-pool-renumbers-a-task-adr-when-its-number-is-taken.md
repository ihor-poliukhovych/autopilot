# 0053. The pool renumbers a task's ADR when its number is taken

## Status

accepted

## Date

2026-12-06

## Context

An ADR is a file `NNNN-title.md`, and a new one takes "the next free number". Pool tasks run in parallel, each in
its own worktree, so two tasks that start from the same commit both see the same next free number. The number is a
counter that parallel work races on.

On 5 and 6 December 2026 task 762 wrote its record as 0047 while another task merged a different 0047 into the
integration branch. The two files have different names, so git merged them without a conflict, and the branch then
held two records numbered 0047. `AdrStructureTests` failed with "number 0047 is used by more than one ADR". A triage
note told the agent to use 0048; the agent made a 0048 copy and could not delete the 0047 one, and the task looped
for hours. The same day a person renumbered records by hand twice more as the base branch moved.

The number cannot be known when the task starts, only when its branch meets the other branch. An agent round is a
poor way to fix it: it costs a run, and the agent has to find every place the number is written.

## Decision

A step in code, `AdrNumberRepair`, runs after every merge the pool makes between a task branch and its base, and
gives the task's record the next free number when its number is taken. No agent takes part.

It runs in three places:

- after the base branch is merged into the task branch before the gate (the catch-up merge), with or without a
  conflict round;
- after the base branch is merged into a kept attempt branch when a retry continues it;
- after a task branch is merged into the integration branch, before the build and tests of that merge.

What it does, for the folder named by `adr.path`:

1. It lists the ADR files of the merged tree. When no number is used twice, it changes nothing and makes no commit.
2. A record is the task's when its file is on the task's side of the merge, is not in the merge base and is not
   on the other side. Only such a record is ever moved or edited.
3. For a number used by a task's record and by a record that is not the task's, the task's record moves to the
   highest number in the folder plus one, with `git mv`. Two such records get two numbers, in file name order.
4. It rewrites the number in the record's `# NNNN.` heading and, in the files the task changed, on the lines the
   other side of the merge does not have: the old file name, a markdown link whose text is the old number and whose
   target is the record (the row of `README.md`), and the words `ADR NNNN` and `superseded by NNNN`. The words are
   rewritten only when no record had that number at the merge base, so a mention of an older record is never
   changed.
5. It commits the result as `docs(adr): renumber NNNN to MMMM`.

The index `docs/adr/README.md` and `DECISIONS.md` get the `merge=union` attribute in this repository. Every task
appends to the end of both, so without it two tasks that each add a record always conflict there, and a conflict
costs an agent round (in the task branch) or a new run (in the integration branch) before the step can run.

The prompts no longer leave the number to the agent to repair: they say that the pool assigns the final number, and
that a record is never renumbered or copied by hand.

## Consequences

Good: two tasks that pick the same number both merge, with no agent round and no note from a person. A note such as
"use number 0048" is not needed. The step never leaves a copy and never touches a record the task did not add.

Good: the same step repairs a branch that already holds two records with one number, the next time the base is
merged into it.

Bad: the number an agent wrote in its summary or in a commit message can differ from the final one. Text outside
the repository (a task note, a pull request body written earlier) is not rewritten.

Bad: a mention of the number that is not one of the rewritten forms (for example a bare `0047` in prose) stays as it
was. The rewritten forms are the ones this repository uses.

Bad: after a renumbering the rows of the index can be out of numeric order, and the record's number no longer
follows the order in which decisions were made.

Bad: with `merge=union`, two edits of the same existing line of the index or of `DECISIONS.md` are both kept
instead of raising a conflict. Both files are append-only in practice.

Bad: the `D-NNN` numbers of `DECISIONS.md` are picked the same way and can still collide. No check depends on them,
so they are left for a person.

## Alternatives considered

No number until the merge: the task writes its record under a placeholder name and the pool gives it a number when
the task reaches the integration branch. Rejected: it changes the file name rule, the template, the validator, the
Decisions page and the knowledge keeper, and a task's own pull request would show a record without a number. The
renumbering step keeps every convention and only acts when two numbers meet.

Reserving a number for a task in the workspace database before it starts. Rejected: tasks that never write a record
would leave holes, a person's own branch does not go through the pool, and two pools on two machines would still
race.

Leaving it to the agent with a better prompt. Rejected: this is what failed for task 762; a deterministic file
operation does not need a model.

Renumbering inside the test or the validator (accepting duplicates). Rejected: the number is used in links and in
prose, so two records with one number stay ambiguous for a reader.
