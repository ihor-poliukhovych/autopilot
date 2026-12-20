# 0091. Built-in paths that always need a person

## Status

superseded by 0252

## Date

2026-12-06

## Context

Some files steer the agents themselves or the build of the project: the agent instructions, the Claude settings, the
workflow files and the role prompts of this repository. An agent may edit them, but a change that nobody reads can
change how every later run behaves. `paths.risk` covers this only for a project that lists such paths in its own
config.

## Decision

`MergeGate.NeedsPersonPaths` is one public list of built-in patterns: `CLAUDE.md`, `AGENTS.md`, `.claude/**`,
`.github/workflows/**`, `.gitattributes` and `src/Autopilot.Core/Prompts/*.md`. After the `paths.risk` check, `Evaluate`
matches every touched path (the old path of a rename too, normalized, letter case ignored) with `GlobMatcher` and adds
a finding `paths.needs-person` with `HighRisk: true` that names the files. `ProtectedPaths`, the blocked paths, the
Claude run files and the triage park check do not change: agents can still write these files, and the change goes to a
person.

## Consequences

Good: a change to these files is never merged without a person. The list is in one place.

Bad: the list is fixed in code, so a project cannot add to it or remove from it without a code change. The prompt
pattern names this repository's layout and matches nothing in other projects.

## Alternatives considered

- Add the patterns to `ProtectedPaths`: agents could then not change them at all.
- Put the list in the project config: a project's own agent could edit it, and the built-in list would not hold.
