# 0223. Existing local drafts are published later by an explicit command or button

## Status

accepted

## Date

2026-12-18

## Context

On a GitHub project with the default `local` publisher the pool finished 16 tasks and opened no pull request (issue 750).
Every draft stayed a local branch and a bundle. Nothing said so where the owner looks (the Pool page, the task timeline,
the GitHub intake that promises a pull request, `doctor`), and after switching to the `github` publisher no command
published the drafts made before. ADR 0147 says code leaves the machine only when the owner chooses a publisher; that stays.

## Decision

- A draft made while the publisher was `local` can be published later, with the publisher the owner has chosen at that time,
  and only by an explicit act: `autopilot publish <id>` (or `--waiting` for all), the "Publish waiting drafts" button on the
  Pool page (`POST /drafts/publish`), or the confirmed offer Settings makes when the publisher changes from `local` to a remote
  one. Nothing is published as a side effect of saving.
- A waiting draft is a task whose run folder holds a passed gate (`gate.json`) and `PULL_REQUEST.md`, whose task branch still
  exists locally, and that has no `published.json`. Publishing pushes the branch, opens one pull request with the stored
  description, and writes `published.json`; a second call finds it and changes nothing. A refusal names its reason: no passed
  gate, no local draft, or the publisher is `local`.
- The title follows the repository's title rule (the pattern of `.github/workflows/pr-title.yml`): the configured title when it
  matches, else a conventional one of at most 72 characters cut at a word. A task from a GitHub issue gets `Closes #N`, as for
  a draft the pipeline publishes.
- The setup wizard only shows a warning, with a link to the Settings publisher card, for a GitHub remote with the local
  publisher; it saves no publisher. `doctor` and Settings warn when the GitHub intake or `closeOnMerge` is on, the remote is
  GitHub and the publisher is `local`. The Pool page and the task history say "local branch ..., not pushed" or show the pull
  request link, and "PRs go to <base>" only when the publisher pushes.

## Consequences

Good: the silent local default becomes visible, and the drafts of a night can be published in one step without hand work.

Bad: a draft published by an earlier Autopilot version through the `github` publisher has no `published.json`, so it counts
as waiting once; publishing it again only updates its open pull request.

## Alternatives considered

- Pre-select `github` in the wizard: it changes when code leaves the machine without a choice (contradicts ADR 0147).
- Publish waiting drafts automatically on a publisher change: pushes code without a confirm.
