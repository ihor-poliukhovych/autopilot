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

## Decision

- Every run starts with `--session-id <id>` (or `--resume <id>` for a resumed pipeline session) and never with
  `--no-session-persistence`. A run whose caller gave no id gets a new GUID from the runner. This makes the id of
  `tool-results`, the transcript and the hook the same, which is the condition of ADR 0221.
- The access rule of ADR 0221 is unchanged: `ToolPolicyEvaluator.SessionToolResultsFolder` still needs the transcript name
  to match the session id, and another session's folder stays refused.
- When such a run ends (whatever the end), the runner deletes `<config>/projects/<slug>/<id>.jsonl` and the `<id>/` folder,
  in the config folder of the sign-in the run used. Only a session the runner itself made is deleted.
- A session id given by the caller (a pipeline session that a retry may resume, kept in the checkpoint) is never deleted by the
  runner.

## Consequences

Good: a run can read back the large output it produced; no transcripts pile up from runs nobody resumes.

Bad: a pipeline session that ended well is not deleted by the runner and stays in the config folder; its clean-up is left
open. A run killed hard (the Autopilot process itself) leaves its session behind.

## Alternatives considered

- Relax the id match in `SessionToolResultsFolder`: would widen the rule of ADR 0221 to other sessions.
