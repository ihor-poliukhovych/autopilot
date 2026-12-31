# 0341. Auto-merge needs the commit the gate judged

## Status

accepted

## Date

2026-12-31

## Context

ADR 0289 binds auto-merge to the head the publisher pushed. The gate judges a commit earlier: between the two the publish step can
renumber a decision record (ADR 0053), and nothing compared the pushed head with the judged one. The built-in list of paths that need a
person (ADR 0252) held agent instructions and `.gitattributes` in the root folder only, while Claude Code and git read them in every
folder.

## Decision

- `PublishRequest.HeadCommit` carries the commit the gate judged. When the pushed head is another commit, or the judged one is not
  known, `GitHubPublisher` does not turn auto-merge on and the reason names both. The pull request is published as usual.
- A commit that renumbers a decision record becomes the judged one. The list of changed files is read again from it. When the
  commit is not exactly the renumbering on top of the judged commit (a commit hook changed it, or the branch had moved), or the list cannot be read, the change waits for a
  person.
- `MergeGate.NeedsPersonPaths` has `**/CLAUDE.md`, `**/CLAUDE.local.md`, `**/AGENTS.md`, `**/.claude/**` and `**/.gitattributes`. This amends ADR 0252 (which
  replaced ADR 0091) and ADR 0335; the effect stays the one of ADR 0258.

Git commands of Autopilot ignore local replacements of commits (`git replace`), so the files and the diff are the ones that are pushed.

## Consequences

Good: a pull request that merges without a person holds the commit the gate judged, with at most the new number of a record, and the references to it, on
top.

Bad: a project with agent instructions in subfolders gets a draft for a person when a task changes them.

A project whose commit hook reformats files gets a draft for a person when a renumbered record is reformatted.

## Alternatives considered

- Run the gate again after a renumbering: rejected, it costs a full build and test run for a changed file name.
- Commit the renumbering without hooks: rejected, ADR 0327 keeps the project's hooks on every commit.
