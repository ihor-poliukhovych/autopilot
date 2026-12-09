# 0129. The workspace home folder is read into agent prompts after project knowledge

## Status

accepted

## Date

2026-12-09

## Context

A person keeps rules, skills and notes that apply to every project (their own style, their glossary). Today each
project must repeat them in its own knowledge folder or repository. The Autopilot workspace already has a per-user folder
(`~/.autopilot`), so a `home/` folder there is a natural place for them.

## Decision

- Only the default home folder is read: `home/` inside the workspace root (`AUTOPILOT_WORKSPACE`, else `~/.autopilot/home/`).
  There is no setting for another path; an external `home.path` is left for a later task.
- In it, Autopilot reads the index file (`AGENTS.md`, else `CLAUDE.md`) and the `knowledge/` folder, scanned with the same
  layout and front matter as a project's knowledge folder. Nothing else in the folder is read; links are skipped.
- Home entries get a `home/` path prefix and are placed after the project's entries (repository, workspace store and
  repository assets). A project entry at the same relative path wins (`docs/knowledge/rules/x.md` over `home/rules/x.md`).
- The prompt budget `KbPromptSection.TokenBudget` counts both sources; project entries are counted first.
- The prompt shows home entries under their own heading with a content hash, so the prompt log tells which home content a run saw.
- A project opts out with `"home": false` in its settings (`AutopilotConfig.Home`, default true; part of the config, so
  a settings save keeps it).
- The folder is read-only for agents, like the other knowledge sources. A missing folder means no home entries; an unreadable
  one is skipped with a warning and never fails a run (`autopilot doctor` warns too).
- The Knowledge page lists the entries in a Workspace group with the folder and content hash. A person edits them there in
  place, because the folder belongs to Autopilot: the save goes to the file with no pull request.

## Consequences

Good: personal rules reach every project once. A project can override or leave them out. The hash makes runs comparable.

Bad: a run's prompt now depends on a file outside the repository, so two machines can differ. Home entries use part of the
shared prompt budget.

## Alternatives considered

- A configurable home path: more surface to secure, and the default covers the need.
- Home entries before project entries: the project would lose the budget to personal notes and could not override them.
- A separate size cap for the home folder: needs a second limit to explain; one budget is simpler.
