# 0317. An unchanged test of the red-test step does not put a task outside its paths

## Status

accepted

## Date

2026-12-29

## Context

A task can limit its paths (ADR 0061). The red-test step may write a test file outside them, and a rebuild of an attempt
keeps that file. The gate then reported it as `scope.task-paths` and asked to revert it, but removing it trips the guard
of the red tests. The task could go round until its retries were used up. The file is the pool's own work, not the
implementer's. Leaving it out softens a gate rule, so the exception has to be as narrow as it can be.

## Decision

`scope.task-paths` leaves out a test file only when the red-test step created it, it has the same content and mode at the
judged head as in that step's commit, and the change at its path adds a file against the judged base.

- At the end of the step the pipeline writes `red-test-files.json` in the run folder: the step's commit and, for each
  ordinary file that the commit has and the head before the step had not, its path, mode and blob id. The content id is
  recorded, so the check does not depend on the commit still being there. No commit message and no file in the worktree
  is read.
- A file that was there before the step is never recorded, also when the step added a test to it. Neither is a rename,
  a link or a submodule.
- The gate compares paths exactly as git spells them, and the file must match `gate.testPaths`.
- The change at that path must be an addition, or a rename with that path as the new one. When the judged base has a file
  there, the change is a modification or a type change and is reported: keeping the red test then drops what the base has.
  The old path of a rename is never left out.
- The judged change does not show what the base got after the judged base, and the merge of the base before the gate can
  be undone. So neither the judged base nor the current tip of the base branch, as the pipeline resolves it and as the
  remote-tracking branch has it, may have anything at the path: no file, link, folder or submodule, in any case, and no file in place of one of its folders. When
  the tip cannot be read, the file is reported. The pipeline reads the refs it has and fetches nothing for this.
- A missing or unreadable record vouches for nothing. The step removes the record before it runs, and a clean start of
  an attempt removes it. A continued, rebuilt or restarted run keeps it. A second run of the step carries over only the
  files that were still unchanged when it started.
- The warning `scope.red-test` names the files that were left out.
- No other rule changes. The gate of a conflict update (ADR 0301) reads the same record.

## Consequences

Good: `scope.task-paths` no longer rejects a task for an unchanged test file that the red-test step created outside its
paths, as long as neither the judged base nor the current tip of the base branch has anything at that path. When the
judged change holds that path and its content or mode differs from the step's, or one of those two has something there,
the rule reports it.

Bad: a test that the red-test step added to an existing file outside the paths is still reported, so such a task can still
be rejected for a test the pool wrote, and needs wider paths or a person. So can a task when the base got a file at the
path of its red test meanwhile, also one that differs only in case. The record is as trustworthy as the rest of the run folder (`red-tests.json`, the stored
triage): an agent's file tools cannot write there, but code it makes the tests execute runs as the same user. A change
that was made and then reverted to the exact content and mode counts as unchanged.

## Alternatives considered

- Add the red test files to the task's paths: the implementer could then change them without a finding.
- Find the red commit by its message or by `diff-scopes.json`: a message is written by anyone who commits, and the list
  is only a view of the history.
- Use `red-tests.json`: it holds every test file the branch changed, also files that existed before, and it cannot tell
  modes apart.
- Also leave out an existing file the step only added tests to: the gate would have to judge which part of the file is
  whose.
