# 0302. Recorded sessions are deleted on project remove and eval end, and a bad record does not stop a rename

## Status

accepted (the Consequences line about deleting sessions still in use is replaced by [0308](0308-project-remove-delete-data-refuses-while-work-is-active.md))

## Date

2026-12-28

## Context

[ADR 0287](0287-every-run-starts-with-a-session-id-and-the-runner-deletes-the-session-when-it-ends.md) deletes the stored
claude sessions of runs and keeps a record per session in the workspace. Three gaps were left (task 1287):

- `project remove --delete-data` deleted the run folders. A missing run folder keeps a session, so the recorded sessions of
  that project stayed in the Claude config folder for ever.
- `SessionRecordPaths.Move`, called by `project rename`, did not catch the `ArgumentException` that a record with a
  duplicate key makes the JSON parser throw, so a finished rename reported an error and later records were not rewritten.
- `autopilot eval` runs without a workspace, so its sessions were not recorded and never deleted.

## Decision

- `ProjectRegistry.Remove(key, deleteData: true)` first deletes every recorded session whose run folder lies inside the
  project's workspace folder (`SessionRecordPaths.DeleteInside`): the transcript and the session folder in each recorded
  config folder, then the record. A record of another project, also one whose folder name starts the same, is not touched.
  Without `--delete-data` nothing is deleted. A session that cannot be deleted keeps its record.
- `SessionRecordPaths.Move` handles each record on its own: one that cannot be parsed, also for a duplicate key, keeps its
  old content and the other records are still rewritten.
- `autopilot eval` wraps each runner it makes so that it remembers the session ids the pipeline gives to agent runs. When the
  eval ends, whatever the end (a failed case, an infrastructure stop, cancellation), it deletes those sessions in the Claude
  config folder. Other sessions are not touched. A session the runner made itself is already deleted by the runner.

## Consequences

- No transcript of a removed project or of an eval stays on disk.
- Core keeps a small copy of the folder deletion, because it cannot refer to the ClaudeCode project.
- A session of a project removed while a process still uses it is deleted too; `--delete-data` means the data goes.

## Alternatives considered

- Leave the sessions to the sweep: it keeps a session whose run folder is gone, so they would stay for ever.
- Record the sessions of an eval in a temporary workspace: the pipeline gives ids only to runners that resume, and a
  wrapper that remembers the ids is smaller and also works with a fake runner in tests.
