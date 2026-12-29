# 0308. `project remove --delete-data` refuses while work of the project is active

## Status

accepted

## Date

2026-12-29

## Context

[ADR 0302](0302-recorded-sessions-are-deleted-on-project-remove-and-eval-end-and-a-bad-record-does-not-stop-a-rename.md)
says that a session of a project removed while a process still uses it is deleted too. The review of that change (issue
1060, task 1298) found that a running session can write its transcript again after the deletion, and then no record
names it. Related gaps were found in the same review: a session that could not be deleted kept a record that the sweep
never deleted (its run folder was gone) and nothing was printed, a failing transcript deletion skipped the session folder,
and a run folder path with `..` was compared as text.

## Decision

- `project remove --delete-data` refuses while the project has an active run lock, an alive pool run or a held task lock.
  It prints why and deletes nothing: no project row, no workspace folder, no session, no record. The check is
  `ProjectActivity.ActiveWork`, the same one `project rename` uses. Without `--delete-data` nothing changes.
- A recorded session that cannot be deleted keeps its record without the run folder, so the next
  `ClaudeSessionRecords.Sweep` deletes it once that is possible. The command prints a line with the id of each such session.
- The transcript and the session folder are deleted independently of each other.
- The run folder of a record is made absolute with `Path.GetFullPath` before the prefix check.

## Consequences

- The data of a project is deleted only when nothing writes to it, so no session is written after its deletion.
- A person must pause the pool before removing the data of a project.

## Alternatives considered

- Delete while active and accept the late write: leaves a transcript that no record names.
