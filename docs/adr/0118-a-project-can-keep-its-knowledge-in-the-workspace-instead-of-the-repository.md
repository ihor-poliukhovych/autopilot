# 0118. A project can keep its knowledge in the workspace instead of the repository

## Status

accepted

## Date

2026-12-08

## Context

Decision record 0030 sends every knowledge change to the branch `kb/updates` and a draft pull request, and agents read the
committed base branch. In a repository where anything that leaves the machine needs a person's approval first, or where notes
about how agents should work do not belong, this means Knowledge is not used. Without a remote the change stays as uncommitted
files, which agents do not read. The owner decided on 8 December 2026 (issue 306, task 882) that a project can choose where its
knowledge is kept. Task 875 puts an auto-accepted code style rule into the same place.

## Decision

The project setting `kb.storage` is `repository` (default) or `workspace`.

- `repository`: unchanged, decision record 0030 applies.
- `workspace`: knowledge entries are files in the project's workspace folder, in `<project data folder>/kb`. That folder mirrors a
  repository, so an entry has the same project-relative path as in a repository (`docs/knowledge/rules/a.md` is the file
  `<project data folder>/kb/docs/knowledge/rules/a.md`). Saving, editing and deleting an entry and accepting a proposal write the
  file at once. Nothing is committed, pushed or published, and no pull request is opened.

In workspace mode agents are given the workspace entries next to the repository's: the prompt section, `kb_search`, `kb_list`
and `kb_read` (and the Ask box) read both. Where both have an entry at the same path the workspace entry wins. Agents still only
propose through `kb_propose`; a proposal applies only after a person accepts it, and it is applied to the workspace. A change to
an entry that only the repository has is made on a copy in the workspace, which from then on wins at that path.

Decision records (`docs/adr`) are not affected: they stay in the repository under decision record 0030.

The save button names what will happen: "Save and open a pull request" in repository mode with a remote and a publisher,
"Save" otherwise. Switching the setting does not move entries. The Knowledge page of a workspace project shows the workspace
entries; the repository's entries are still given to agents.

This amends decision record 0030 for workspace storage only: its rule that agents read only the committed base branch holds
for the repository, and the workspace store is a second source that needs no commit.

## Consequences

Good: a project that may not push, or does not want notes in its repository, can use Knowledge. A change acts for agents at once.
Task 875 can put its rule in the store with the same reading path.

Bad: workspace entries have no pull request review and no git history of their own (the workspace folder is not versioned for them),
and they exist on this machine only. Refresh of a proposal needs git history, so it is not offered for an entry kept in the workspace;
Edit and accept and Reject still work. The Knowledge page does not list the repository's own entries of a workspace project.

## Alternatives considered

Only relabelling the save button: it does not make knowledge reach agents without a pull request. Removing the publisher: it also
removes draft pull requests for tasks. A separate path scheme for the workspace: it would need a mapping in every reader and
writer; mirroring the repository layout lets them all work unchanged.
