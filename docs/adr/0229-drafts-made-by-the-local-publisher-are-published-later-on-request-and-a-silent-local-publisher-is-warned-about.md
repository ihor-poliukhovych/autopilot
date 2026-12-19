# 0229. Drafts made by the local publisher are published later on request, and a silent local publisher is warned about

## Status

accepted

## Date

2026-12-19

## Context

On a GitHub project the pool finished 16 tasks overnight and opened no pull request (issue 750). `modules.publisher.type` was `local`
(the default), so every draft stayed a local branch and a bundle. Nothing said so: the Pool page said "PRs go to main", the task
timeline said "draft-pr done", and the GitHub intake promised the reporter a pull request. After the owner switched to `github`, the
drafts made before the switch stayed local, and no command published them.

ADR 0147 says the publisher changes only by an explicit choice, because code leaves the machine only when the owner chooses a publisher.
ADR 0197 defines the github publisher: it pushes the task branch and opens one pull request per task with `gh`.

## Decision

1. **Warnings, no default change.** `autopilot doctor` and the publisher card of the Settings page warn when the GitHub intake (or
   `closeOnMerge`) is on, the remote is GitHub and the publisher is `local`. The setup wizard shows a warning with a link to the Settings
   publisher card for a GitHub remote; it saves no publisher, so ADR 0147 holds.
2. **Say where a draft went.** The Pool page and the task timeline say "local branch autopilot/N, not pushed" for a draft made by the local
   publisher, and the pull request link for a pushed one. "PRs go to <base>" is shown only when the configured publisher pushes.
3. **Publish later.** `autopilot publish <id>` publishes the existing local draft of a task with a passed gate through the current
   publisher: it pushes the branch and opens one pull request with the repository's title rule (at most 72 characters, cut at a word) and
   `Closes #N` for a task from a GitHub issue. The body is the stored `PULL_REQUEST.md`. The pull request address is stored on the run, so a
   second call changes nothing. It refuses when the publisher is `local`, the task has no passed gate, or there is no local draft. The
   Pool page button "Publish waiting drafts" (`POST /pool/publish-drafts`) does the same for every waiting draft.
4. **An offer, never an automatic push.** When Settings shows a saved remote publisher and local drafts wait, the publisher card offers
   "Publish waiting drafts". Nothing is pushed without that click.

A task merged into the integration branch (or a release's one) is not a waiting draft: its change travels in the final pull request, so
the Pool page, the button, the Settings count and `autopilot publish` all skip it. A task finished without an integration branch is a
waiting draft even though the pool recorded it as merged.

Only the github publisher is supported by publish-later; for another remote publisher the command says so and does nothing.

## Consequences

Good: the silent-local problem is visible where the owner looks, and drafts made before a switch can be published without manual git and
gh work. ADR 0147 still holds: nothing is pushed or switched without a choice.

Bad: publish-later has its own title and body path next to the pipeline's publish step, and an Azure DevOps publisher is not covered.

## Alternatives considered

- Propose `github` in the wizard for a GitHub remote: rejected; pre-selecting it would change when code leaves the machine (ADR 0147).
- Publish waiting drafts automatically when the publisher changes: rejected; it pushes code without a click.
