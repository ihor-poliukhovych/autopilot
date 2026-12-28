# 0287. Every run starts with a session id and the runner deletes the session when it ends

## Status

accepted

## Date

2026-12-28

## Context

ADR 0221 lets an agent read its own session's `tool-results` folder, with the session id taken from the hook's
`transcript_path`. A run started with `--no-session-persistence` saves its tool output under another id than the hook's
`session_id` and transcript name, also when `--session-id` is passed, so Read and Grep were refused again (issue #905).
Scheduled runs, triage and reviewer runs without a session id ended as "blocked" whenever they printed a large list.

Keeping sessions puts transcripts on disk, and a transcript can hold secrets that commands printed. So they are deleted
as soon as nobody can use them.

## Decision

- Every run starts with `--session-id <id>` (or `--resume <id>` for a resumed pipeline session) and never with
  `--no-session-persistence`. A run whose caller gave no id gets a new GUID from the runner. This makes the id of
  `tool-results`, the transcript and the hook the same, which is the condition of ADR 0221.
- The access rule of ADR 0221 is unchanged: `ToolPolicyEvaluator.SessionToolResultsFolder` still needs the transcript name
  to match the session id, and another session's folder stays refused.
- Deleting a session means `<config>/projects/<slug>/<id>.jsonl` and the `<id>/` folder. The config folder is the one the
  claude process reads: the sign-in's, else `CLAUDE_CONFIG_DIR` (a relative one from the folder the process starts in),
  else `~/.claude`.
- **Record first.** Before claude starts, the runner writes `<workspace>/claude-sessions/<id>.json`: the config folders of
  the session, and the Autopilot process and then the claude process that use it. It removes the record after the clean-up.
- **A session the runner made** is deleted when its run ends, whatever the end (success, failure, time limit, cancelled
  token), also when its record cannot be read any more.
- **Killed hard** (the Cancel button, a crash, SIGTERM): the clean-up never ran. At the start of every run the runner
  sweeps the records whose processes are all gone. Only recorded ids are ever deleted.
- **In doubt a process is alive.** On Linux a live process id is not the recorded process only when the boot id or the
  start tick in `/proc/<pid>/stat` differs; a start time worked out from the wall clock moves when the clock is set.
  On other systems a live process id keeps the session.
- **A session given by the caller** (a pipeline session that a retry may resume) stays while the checkpoint of its run
  folder holds its id. It is recorded only when the checkpoint holds it at the start of the run. When the checkpoint
  drops or replaces the id (success, a new session, a rejected change, a removed checkpoint), a sweep deletes it, in every
  sign-in folder it ran in. A sweep also runs when `ImplementAsync` ends. A checkpoint that cannot be read, or a run
  folder that is not there, keeps the session. `project rename` points the records to the new run folders.
- **Deleted later.** A sweep leaves a session whose transcript was written in the last 60 minutes, because a person may
  have continued it by hand (`claude --resume`). A session of Autopilot is deleted later all the same, so a person who
  wants to keep one copies it. The clean-up at the end of a run does not wait.
- **A deletion that fails** is tried three times, briefly, at the end of a run, and once in a sweep. One log line per
  process names the id, the config folder and the type of the error, never content. The record stays for a later sweep.
  The result of the run does not change. A record that is broken is left alone and never stops a run.

## Consequences

Good: a run can read back the large output it produced; transcripts of runs nobody can resume do not stay.

Bad, not covered:

- Deletion after a hard kill, or after the pool removes a checkpoint on merge or discard, waits for the first run of the
  same workspace that starts after the 60 minutes.
- A session that a retry could resume stays for as long as its checkpoint does, also when no retry ever comes. So does a
  session whose run folder was removed, or moved by something other than `project rename`.
- Outside Linux a session stays while any process has the recorded id.
- Sessions stored before this record existed, and runners built without a workspace, are not swept.
- A process that claude started and that outlives both claude and Autopilot is not looked at. Neither is a crash in the
  moment between the start of claude and the writing of its process id.
- A crash that leaves claude running keeps the session until that claude process ends.
- A record that cannot be written, or that is broken, leaves a hard-killed run unswept.

## Alternatives considered

- Relax the id match in `SessionToolResultsFolder`: would widen the rule of ADR 0221 to other sessions.
- Delete old transcripts by age in the config folder: it would delete sessions Autopilot did not start.
- Have the Cancel button delete the session itself: it covers neither a crash nor SIGTERM; the sweep covers all three.
