# 0157. A project can open a normal pull request instead of a draft

## Status

accepted

## Date

2026-12-12

## Context

ADR 0018 (D-015) says Autopilot's pull requests are drafts and that the module has no call to mark one ready,
vote, set auto-complete or complete it. ADR 0030 does the same for the knowledge base pull request. But a task's
pull request opens only after the agent review and the merge gate, so it is already meant for a person. For such
a project the draft state adds a click and nothing else.

## Decision

This amends the "pull requests are drafts" rule of ADR 0018 (D-015), and the word "draft" in ADR 0030.

A project setting `publisher.draft` (top level of `autopilot.json`, default `true`) decides how Autopilot opens
a pull request. With `false` it opens a normal one:

- Azure DevOps: the task's pull request and the knowledge base one are created with `isDraft: false`.
- GitHub: the pool's final pull request and the knowledge base one are created without `gh pr create --draft`.

The setting changes only how a pull request is opened. In both cases Autopilot never votes, marks a pull request
ready, sets auto-complete, completes or merges one by itself. An open pull request that is reused keeps the state
it has.

Two things a person starts stay as they were: `autopilot pool integration merge` (it marks a draft ready and
merges at the reviewed commit), and `autopilot ado pr create` and `ado pr update`, which do what their command
says.

The setting is separate from `modules.publisher`, because the pool's final pull request is opened with `gh`
whatever that module is. The UI says "PR" or "Draft PR" after the setting.

## Consequences

Good: a reviewer gets a pull request that is ready, with no extra click. Existing projects see no change.

Bad: with `false`, branch policies, required reviewers and pipelines that skip drafts act as soon as the pull
request opens, and in a repository that allows it a person or a repository rule can merge it at once. The words
in the UI follow the current setting, so a pull request opened before a change of the setting can be named
differently from its state.

## Alternatives considered

- Mark the draft ready after creating it: rejected, the module keeps having no such call.
- A key inside `modules.publisher.settings`: rejected, it would not reach the `gh` paths of a project whose
  publisher is `local`.
- Make normal pull requests the default: rejected, it would change existing projects without a word.
