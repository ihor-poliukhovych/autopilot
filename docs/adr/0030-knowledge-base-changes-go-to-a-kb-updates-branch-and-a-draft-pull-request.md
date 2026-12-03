# 0030. Knowledge base changes go to a kb/updates branch and a draft pull request

## Status

accepted

## Date

2026-11-28

## Context

The knowledge base is files in the repository. Proposals come daily from finished tasks, and people also
edit entries by hand. Autopilot is not allowed to commit to the base branch. Loose uncommitted files are
lost easily and are invisible to agents that work in worktrees.

This record is the owner decision of 28 November 2026. It replaces any "uncommitted change" or "commit to
the repository" wording in earlier texts.

## Decision

Saving an entry and accepting a proposal write the files on a dedicated branch `kb/updates`. The branch
is named by the project's branch template and cut from the project's base branch. Autopilot opens or
updates ONE draft pull request for it, with the title from the project's PR title template.

All knowledge base changes of the period collect in that branch and pull request until a person merges
it. Autopilot never merges it and never touches the base branch. The commit author is the person's
configured git identity.

Agents read the committed base branch, so an accepted change acts only after the merge. Until then the
page marks it "Pending in PR #N".

Publishing goes through the project's publisher (the tracker connector). A project without a remote falls
back to uncommitted changes in the project folder, with the list of changed files.

## Consequences

Good: history and review come for free, and nothing is lost or left loose in a working folder.

Bad: there is one long-lived pull request that a person has to merge regularly, and agents see changes
only after the merge.

Not built yet: the Decisions page (PR 162) and the Knowledge page currently keep their edits as
uncommitted changes in the project folder. Both must move to the `kb/updates` branch and draft pull
request flow described here. No open task for that implementation exists at the time of writing (checked
in the open task list on 3 December 2026).

## Alternatives considered

Uncommitted changes only: rejected because the files are lost easily and agents in worktrees do not see
them.

Direct commit to the base branch: rejected because Autopilot is not allowed to commit there, and a change
would skip review.
