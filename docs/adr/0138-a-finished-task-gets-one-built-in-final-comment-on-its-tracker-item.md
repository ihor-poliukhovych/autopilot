# 0138. A finished task gets one built-in final comment on its tracker item

## Status

accepted

## Date

2026-12-09

## Context

When the work of a task is in the base branch, a reviewer who reads the tracker item wants to see what was done, the pull request
and how to check it. ADR 0110 lets the `released` event carry a `sync.writeBack` rule with a comment, but the template only knows
the pull request, branch and commit, so each project wrote its own text and the summary and the test steps were out of reach.
The Azure DevOps connector also put the line "Written by Autopilot" on every comment, which a project may not want on a page
its customers or colleagues read. The issue (#408) also named `sync.writeBack.states.doneOn` and the triage comment's settings,
(`doneOn` has since come with ADR 0135; the triage comment is still open); the owner decided to build this now on `released` alone and not to wait for them.

## Decision

- The `released` event stores `summary` and `testing` (the implementer's summary and the tests that prove the change, read from
  the run's `evidence.json`) and `files` (the files of the released commit, only for a squash or merge commit of a pull request).
  The placeholders `{summary}`, `{testing}` and `{files}` are available to every write-back comment.
- A new setting `sync.writeBack.finalComment` has `mode` (`off` by default, `preview`, `on`), `language` (`en` by default, `pl`,
  `uk`, `ru`) and `signature` (`none` by default, or `autopilot`). When its mode is not `off` and the project's `released` rule has no
  comment, the item gets the fixed text "What was done / Pull request / Commit / Changed files / How to check", one paragraph per
  line, written by code from the event. A `released` rule with its own comment wins. The tag, state and close of the `released`
  rule (when `sync.writeBack` has one and is on) go in the same write, after the comment.
- With `signature: none` the text names no tool, agent, budget, pool, inbox or slot, and the Azure DevOps connector leaves out its
  marker line; the `ref:event:<key>` line stays, because it is what keeps the comment from being posted twice.
- The write is stored once per `released` event (one per task and commit) in the write-back outbox, so a rerun, a restart or a
  second `close-merged` adds nothing; `preview` stores the text and sends nothing; a failure leaves the write pending and the
  run's report says so; a comment with a secret-looking string is refused. All as ADR 0110.
- `sync.writeBack.states.doneOn` (ADR 0135) decides on which event the item moves to the done state; the final comment stays on
  `released` as decided here, and when `doneOn` is `released` the state and the comment go in one write, comment first. The
  triage comment stays with its own issue; it can reuse
  `FinalCommentConfig` and `FinalCommentText`.

## Consequences

Good: a project gets a useful final comment by setting one mode; nothing changes for a project that does not.

Bad: the wording is fixed (four languages) and is not a template; a project that wants other text uses a `released` rule and
the new placeholders. The `mode` here is separate from `sync.writeBack.mode`, so two modes exist until the settings are merged.

## Alternatives considered

Wait for #406 and the triage comment and share their settings: it blocks a finished feature on two that have no date.
Use the draft pull request event: the work is not done yet at that point. A template with defaults inside the rule: language
and signature would still need settings, and a default template cannot leave a missing part out.
