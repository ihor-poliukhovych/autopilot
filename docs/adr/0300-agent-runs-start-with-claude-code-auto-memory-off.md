# 0300. Agent runs start with Claude Code auto-memory off

## Status

accepted

## Date

2026-12-28

## Context

Claude Code keeps an auto-memory: notes of the person who works on the computer, stored in the Claude config folder
per project (`projects/<project>/memory/MEMORY.md`) and loaded into the model's context at the start of a session. In a
test with a made-up config folder, a run started from a git worktree got the auto-memory of the main clone. An agent run
could therefore see a person's private notes and repeat them in a commit, a pull request or a report, and the notes
changed the agent's behaviour in a way that no run folder shows.

## Decision

- Every agent run (triage, implementer, review, scheduled, research, skill, master) starts `claude` with
  `CLAUDE_CODE_DISABLE_AUTO_MEMORY=1`. `ClaudeEnvironment.ApplyForRun` sets it next to
  `CLAUDE_CODE_DISABLE_BACKGROUND_TASKS`, after the allow-list, `passEnvironment` and the run's own variables, so no value
  in Autopilot's own environment can turn auto-memory back on for a run.
- The switch is the process environment of the `claude` process only. Autopilot writes no file and changes no setting in
  the Claude config folder (`CLAUDE_CONFIG_DIR` or a sign-in folder), so a person's own Claude Code sessions keep their
  auto-memory.
- Build, test and gate commands never go through `ApplyForRun` and do not get the variable.

## Consequences

- A run does not load or write a person's notes; its behaviour depends on the run folder and the project files.
- Oldest supported version: the variable is documented for Claude Code as the way to turn auto-memory off. The exact first
  version that reads it was not checked here; a Claude Code that does not know it ignores the variable, so such a run
  would still load auto-memory. This is not verified by a test of the real program.

## Alternatives considered

Writing `autoMemoryEnabled: false` into the Claude config folder's settings: it would also switch off a person's own
sessions and change a file Autopilot does not own. A per-run empty config folder: it would lose the sign-in.
