# 0128. Repository agent files can be chosen one by one

## Status

accepted

## Date

2026-12-08

## Context

`repoAssets` turns a whole group of the repository's own agent files on or off (`none`, `rules`, `rules+skills`). The
"rules" group takes every `CLAUDE.md` and similar file. A `CLAUDE.md` written for interactive work can hold process
instructions ("describe your approach and wait for approval") that work against an unattended run, and there was no way to
take the code rules without it. The detector also did not skip `.claude/worktrees/`, so copies of rule files from local
worktrees were listed as the project's own, and it was easy to miss that no project rule reaches the agent until a person
selects one.

These files are instructions from the repository, so they stay a prompt-injection boundary (ADR 0105, docs/REPO-ASSETS.md):
nothing is turned on for a person.

## Decision

- The detector skips `.claude/worktrees/` and any nested folder that has a `.git` file (a linked worktree or submodule).
  `.claude/rules/**` files (`.md`, `.mdc`) are rules and instructions.
- A new optional project setting `repoAssetFiles` lists repository-relative paths of single files. It is empty by default.
  A listed file is given to the agent whatever `repoAssets` says; the group values keep working unchanged.
- Only a file the detector finds as rules or skills can be given. Config paths must be plain relative paths (no `..`, no
  drive, at most 100). MCP config, settings and any path the detector does not list are never given, so the setting
  cannot widen the boundary.
- `autopilot project add` asks, when the groups are declined, whether to choose single files and then asks about each one,
  with its size and group. The web wizard and settings page show a tick box per file with size and source. Both say that no
  project rule reaches the agent until one is selected.
- `autopilot doctor` warns (never fails) when a file the agent will get, by group or by selection, contains a phrase that
  asks to wait for a person ("wait for approval", "ask the user" and similar). The check is a plain phrase search.

## Consequences

Good: a person can take the code rules and leave out a process file. Worktree copies no longer appear. Existing settings
keep their meaning.

Bad: two settings now say which files the agent sees. The phrase check can miss wording and fire on a quote. A selected path
that is renamed later silently stops matching; the settings page names it as not found.

## Alternatives considered

- Replace `repoAssets` by a file list: breaks existing values and the auto setup (ADR 0105).
- List files in `context`: works for single documents, but is easy to confuse with repository assets and reads files from
  the base commit, not the working tree.
- Block files that ask to wait: the phrase check is too crude to block on; a warning lets the person decide.
- Rules with `paths:` front matter applied only to matching tasks: left as a follow-up, it needs the task's paths at prompt time.
