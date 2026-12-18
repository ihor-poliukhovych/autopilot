# 0221. An agent may read its own session's tool-results folder

## Status

accepted

## Date

2026-12-18

## Context

When a shell command prints a lot, Claude Code saves the full output under its own config folder, in
`<config>/projects/<slug>/<session id>/tool-results/<id>.txt`, and shows the agent a preview with that path. The file policy
(ToolPolicyEvaluator) refused `Read` and `Grep` there ("outside the worktree"), so the agent lost the output it had asked
for (issue #717). A person approved a narrow read-only exception.

## Decision

This is an exception to the rule that file tools stay inside the worktree (ADR 0005 and the extra and read-only folders).

- The hook reads `transcript_path` (and `session_id`) from Claude Code's hook input. The transcript path must be absolute,
  end in `.jsonl`, and have the shape `<config>/projects/<slug>/<session id>.jsonl`. A `session_id` that is given must equal
  the file name.
- The folder `<config>/projects/<slug>/<session id>/tool-results` is then treated as one more read-only folder for that call:
  `Read`, `Grep` and `Glob` with a full path inside it are allowed. `Write`, `Edit`, `NotebookEdit` and `Bash` stay denied.
- Nothing else is opened: not another session's folder (same or other slug), not `.credentials.json`, `settings.json`, the
  session's `.jsonl` transcript or the slug folder. `..` and links are refused by the same path check as for the other
  read-only folders.
- No `transcript_path`, or one of another shape: no extra folder, the old behaviour.

## Consequences

Good: the agent can read back large output it produced. The exception is one folder of the running session only.

Bad: the folder is outside the worktree, so the agent may read what its own commands printed there, which may include
secrets a command printed. That output was already shown to the agent in its preview.

## Alternatives considered

- Point Claude Code's large-output files into the run folder: depends on a Claude Code setting that does not exist.
- Allow the whole `projects` folder: would expose other sessions' output.
